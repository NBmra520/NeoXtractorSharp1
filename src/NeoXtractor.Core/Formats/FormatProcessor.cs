using System.Xml;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Formats;

/// <summary>Decoded result produced by a format processor (formats/base.py).</summary>
public sealed class FormatDecodeResult
{
    public byte[] Data { get; init; } = [];
    public bool IsText { get; init; }
    public string ProcessorName { get; set; } = string.Empty;
    public Dictionary<string, object?> Metadata { get; init; } = [];

    /// <summary>Returns the payload as bytes (format/base.py as_bytes).</summary>
    public byte[] AsBytes() => Data;
}

/// <summary>Base class for special-format processors (formats/base.py).</summary>
public abstract class FormatProcessor
{
    public abstract string Name { get; }
    public virtual int Priority => 100;

    public abstract bool Probe(byte[] data, ArchiveEntry? entry);

    public abstract FormatDecodeResult? Decode(byte[] data, ArchiveEntry? entry);
}

/// <summary>
/// Registry for built-in and external format processors (formats/registry.py).
/// External plugins are DLLs discovered by <see cref="FormatPluginLoader"/>.
/// </summary>
public static class FormatRegistry
{
    private static readonly Lock Gate = new();
    private static readonly FormatProcessor BuiltIn = new NeoXBxmlProcessor();
    private static FormatProcessor[] _registered = [];
    private static IReadOnlyList<FormatProcessor>? _processors;

    internal static bool HasOnlyBuiltInProcessor =>
        GetAllProcessors() is [var processor] && ReferenceEquals(processor, BuiltIn);

    public static IReadOnlyList<FormatProcessor> GetAllProcessors()
    {
        if (Volatile.Read(ref _processors) is { } snapshot)
        {
            return snapshot;
        }

        FormatPluginLoader.LoadExternalProcessors();
        return Volatile.Read(ref _processors) ?? PublishSnapshot();
    }

    /// <summary>Rescans available DLLs and publishes the current ordered processors.</summary>
    public static IReadOnlyList<FormatProcessor> ReloadProcessors()
    {
        FormatPluginLoader.LoadExternalProcessors(forceReload: true);
        return PublishSnapshot();
    }

    public static void Register(FormatProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        lock (Gate)
        {
            _registered = [.. _registered, processor];
            if (_processors is null)
            {
                return;
            }
        }
        PublishSnapshot();
    }

    private static IReadOnlyList<FormatProcessor> PublishSnapshot()
    {
        while (true)
        {
            FormatProcessor[] registered;
            lock (Gate)
            {
                registered = _registered;
            }

            var external = FormatPluginLoader.Snapshot;
            // Evaluate plugin priorities outside the registry lock.
            var snapshot = Array.AsReadOnly(OrderedByPriority([BuiltIn, .. external, .. registered]));
            lock (Gate)
            {
                if (!ReferenceEquals(registered, _registered) || !ReferenceEquals(external, FormatPluginLoader.Snapshot))
                {
                    continue;
                }

                Volatile.Write(ref _processors, snapshot);
                return snapshot;
            }
        }
    }

    internal static FormatProcessor[] OrderedByPriority(IEnumerable<FormatProcessor> processors)
    {
        var ranked = new List<(FormatProcessor Processor, int Priority)>();
        foreach (var processor in processors)
        {
            try
            {
                ranked.Add((processor, processor.Priority));
            }
            catch (Exception exception)
            {
                Infrastructure.Log.Error($"Cannot rank format processor {processor.GetType().FullName}: {exception.Message}");
            }
        }
        return ranked.OrderBy(item => item.Priority).Select(item => item.Processor).ToArray();
    }

    public static FormatDecodeResult? TryProcessData(byte[] data, ArchiveEntry? entry)
    {
        foreach (var processor in GetAllProcessors())
        {
            try
            {
                if (!processor.Probe(data, entry))
                {
                    continue;
                }

                var result = processor.Decode(data, entry);
                if (result is null)
                {
                    continue;
                }
                if (string.IsNullOrEmpty(result.ProcessorName))
                {
                    result.ProcessorName = processor.Name;
                }
                return result;
            }
            catch (Exception exc)
            {
                Infrastructure.Log.Error(
                    $"Format processor {processor.GetType().FullName} failed on {entry?.Filename ?? "<unknown>"}: {exc.Message}");
            }
        }
        return null;
    }

    /// <summary>Applies matching processors to an entry in-place (process_entry_with_processors).</summary>
    public static bool ProcessEntryWithProcessors(ArchiveEntry entry)
    {
        var result = TryProcessData(entry.Data, entry);
        if (result is null)
        {
            return false;
        }

        entry.SourceData = entry.Data;
        entry.Data = result.Data;
        entry.ProcessedBy = result.ProcessorName;
        entry.HasDecodedView = true;
        entry.FormatMetadata.Clear();
        foreach (var (key, value) in result.Metadata)
        {
            entry.FormatMetadata[key] = value;
        }
        if (result.IsText)
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Text;
        }
        return true;
    }
}

/// <summary>NeoX BXML decoder (formats/bxml.py).</summary>
public sealed class NeoXBxmlProcessor : FormatProcessor
{
    public static ReadOnlySpan<byte> BxmlMagic => new byte[] { 0xC1, 0x59, 0x41, 0x0D };

    public override string Name => "BXML";
    public override int Priority => 10;

    public override bool Probe(byte[] data, ArchiveEntry? entry) =>
        data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual(BxmlMagic);

    public override FormatDecodeResult? Decode(byte[] data, ArchiveEntry? entry)
    {
        var xmlText = ParseBxmlBytes(data);
        return new FormatDecodeResult
        {
            Data = System.Text.Encoding.UTF8.GetBytes(xmlText),
            IsText = true,
            ProcessorName = Name,
            Metadata =
            {
                ["input_extension"] = entry?.Extension ?? string.Empty,
            },
        };
    }

    public static string ParseBxmlBytes(byte[] data)
    {
        var buf = data.AsSpan();

        if (!buf[0..4].SequenceEqual(BxmlMagic))
        {
            throw new InvalidDataException("Not a valid NeoX BXML payload.");
        }

        if (data.Length < 20)
        {
            throw new InvalidDataException("Truncated BXML header.");
        }

        var pos = 12; // magic(4) + total_size(8)
        var tagNames = ReadStringPool(buf, ref pos);
        var attrNames = ReadStringPool(buf, ref pos);

        var attrDataOffset = BitConverter.ToUInt64(buf[(pos)..(pos + 8)]);
        pos += 8;

        var nodeCount = (int)ReadLeb128(buf, ref pos);
        var nodesInfo = new (string Tag, int RelationCount, Dictionary<string, string> Attrs, string Value)[nodeCount];
        for (var i = 0; i < nodeCount; i++)
        {
            var tagIdx = (int)ReadLeb128(buf, ref pos);
            var relationCount = (int)ReadLeb128(buf, ref pos);
            var tagName = tagIdx >= 0 && tagIdx < tagNames.Count ? tagNames[tagIdx] : $"node_{i}";
            nodesInfo[i] = (tagName, relationCount, [], string.Empty);
        }

        for (var i = 0; i < nodeCount; i++)
        {
            var attrCount = (int)ReadLeb128(buf, ref pos);
            var attrs = nodesInfo[i].Attrs;
            for (var j = 0; j < attrCount; j++)
            {
                var attrIdx = (int)ReadLeb128(buf, ref pos);
                if (pos >= buf.Length)
                {
                    throw new InvalidDataException("Unexpected end of file while reading BXML attributes.");
                }
                var typeTag = buf[pos++];
                var key = attrIdx >= 0 && attrIdx < attrNames.Count ? attrNames[attrIdx] : $"attr_{j}";
                attrs[key] = ReadBxmlValue(buf, ref pos, typeTag);
            }

            if (pos >= buf.Length)
            {
                throw new InvalidDataException("Unexpected end of file while reading BXML node value.");
            }
            var nodeTypeTag = buf[pos++];
            nodesInfo[i].Value = ReadBxmlValue(buf, ref pos, nodeTypeTag);
        }

        var elements = new XElement?[nodeCount];
        for (var i = 0; i < nodeCount; i++)
        {
            var info = nodesInfo[i];
            var element = new XElement(SanitizeName(info.Tag));
            foreach (var (key, value) in info.Attrs)
            {
                element.SetAttributeValue(SanitizeName(key), value);
            }
            if (!string.IsNullOrEmpty(info.Value))
            {
                element.Value = info.Value;
            }
            elements[i] = element;
        }

        // Assign children from contiguous child ranges; node 0 is the root.
        var cursor = 1;
        for (var i = 0; i < nodeCount; i++)
        {
            var childCount = nodesInfo[i].RelationCount;
            if (childCount < 0)
            {
                throw new InvalidDataException($"Negative child_count at node {i}");
            }
            if (cursor + childCount > nodeCount)
            {
                throw new InvalidDataException(
                    $"Invalid child_count at node {i}: {childCount}, cursor={cursor}, node_count={nodeCount}");
            }
            for (var c = 0; c < childCount; c++)
            {
                elements[i]!.Add(elements[cursor + c]);
            }
            cursor += childCount;
        }

        if (cursor != nodeCount)
        {
            throw new InvalidDataException($"Tree layout mismatch: cursor={cursor}, expected={nodeCount}");
        }

        XElement? root = null;
        if (elements.Length > 0)
        {
            root = elements[0];
        }
        if (root is null)
        {
            throw new InvalidDataException("BXML contains no nodes.");
        }

        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = true,
            NewLineChars = "\n",
        };
        using var writer = new StringWriter();
        using (var xmlWriter = XmlWriter.Create(writer, settings))
        {
            root.WriteTo(xmlWriter);
        }
        return writer.ToString().TrimEnd();
    }

    private static string SanitizeName(string name)
    {
        // XElement requires valid XML names; fall back for odd internal names.
        if (string.IsNullOrEmpty(name))
        {
            return "node";
        }
        var sb = new System.Text.StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' || c == ':')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }
        return sb.ToString();
    }

    private static ulong ReadLeb128(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (pos >= buf.Length)
            {
                break;
            }
            var value = buf[pos++];
            result |= (ulong)(value & 0x7F) << shift;
            if ((value & 0x80) == 0)
            {
                break;
            }
            shift += 7;
        }
        return result;
    }

    private static string ReadNullTerminatedUtf8(ReadOnlySpan<byte> buf, ref int pos)
    {
        var chars = new List<byte>();
        while (pos < buf.Length)
        {
            var b = buf[pos++];
            if (b == 0)
            {
                break;
            }
            chars.Add(b);
        }
        return System.Text.Encoding.UTF8.GetString(chars.ToArray());
    }

    private static List<string> ReadStringPool(ReadOnlySpan<byte> buf, ref int pos)
    {
        var count = (int)ReadLeb128(buf, ref pos);
        var strings = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            strings.Add(ReadNullTerminatedUtf8(buf, ref pos));
        }
        return strings;
    }

    private static string ReadBxmlValue(ReadOnlySpan<byte> buf, ref int pos, int typeTag)
    {
        switch (typeTag)
        {
            case 0:
                return string.Empty;
            case 1:
                return ReadNullTerminatedUtf8(buf, ref pos);
            case 2 or 4:
            {
                if (pos + 4 > buf.Length)
                {
                    return string.Empty;
                }
                var v = BitConverter.ToInt32(buf[pos..(pos + 4)]);
                pos += 4;
                return v.ToString();
            }
            case 5:
            {
                if (pos + 4 > buf.Length)
                {
                    return string.Empty;
                }
                var f = BitConverter.ToSingle(buf[pos..(pos + 4)]);
                pos += 4;
                return Math.Round(f, 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            case 3:
            {
                if (pos + 1 > buf.Length)
                {
                    return string.Empty;
                }
                var b = buf[pos++];
                return b.ToString();
            }
            case 6:
            {
                if (pos + 4 > buf.Length)
                {
                    return string.Empty;
                }
                var length = BitConverter.ToUInt32(buf[pos..(pos + 4)]);
                pos += 4;
                if (pos + length * 4 > buf.Length)
                {
                    return Convert.ToHexString(buf[pos..]);
                }
                var parts = new string[length];
                for (var i = 0; i < length; i++)
                {
                    var f = BitConverter.ToSingle(buf[(pos + i * 4)..(pos + i * 4 + 4)]);
                    parts[i] = Math.Round(f, 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                pos += (int)(length * 4);
                return "[" + string.Join(", ", parts) + "]";
            }
            case 7 or 8:
            {
                if (pos + 8 > buf.Length)
                {
                    return string.Empty;
                }
                var v = BitConverter.ToInt64(buf[pos..(pos + 8)]);
                pos += 8;
                return v.ToString();
            }
            default:
                return string.Empty;
        }
    }
}

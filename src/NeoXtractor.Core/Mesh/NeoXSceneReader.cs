using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.XmlConverter;

namespace NeoXtractor.Core.Mesh;

public sealed record SceneInstance(string Model, string? LowModel, Matrix4x4 Transform, bool Hidden);
public sealed record SceneChunk(string Name, IReadOnlyList<SceneInstance> Instances);
public sealed record SceneLayout(IReadOnlyList<SceneChunk> Chunks, int SkippedChunks, int InvalidInstances);

public static class NeoXSceneReader
{
    private const int MaxChunks = 1024;
    private const int MaxInstances = 100_000;

    public static SceneLayout Read(IArchiveReader archive, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = NeoXXmlReader.Parse(data);
        var chunks = new List<SceneChunk>();
        var invalid = 0;
        if (root.Element("Scene") is { } scene)
        {
            chunks.Add(ReadChunk(scene, "Scene", Vector3.Zero, ref invalid, token));
            return new SceneLayout(chunks, 0, invalid);
        }

        if (root.Element("SceneHeader") is not { } header)
            throw new InvalidDataException("This document has no scene model layer.");
        var directory = ResourcePath((string?)header.Attribute("ContentPath"))
            ?? throw new InvalidDataException("Missing scene content path.");
        if (!float.TryParse((string?)header.Attribute("ChunkSize"), CultureInfo.InvariantCulture, out var size)
            || !float.IsFinite(size) || size <= 0)
            throw new InvalidDataException("Invalid scene chunk size.");

        var entries = FindChunks(archive, directory + "/", (string?)header.Attribute("ChunkRecord"), token);
        if (entries.Count == 0)
            throw new InvalidDataException($"No scene chunks found under {directory}.");
        var skipped = 0;
        var total = 0;
        foreach (var (name, entry) in entries.OrderBy(pair => pair.Value.Offset.LengthSquared()))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var decoded = entry.Handle.Decode();
                if (decoded.GetLoadError() is not null || NeoXXmlReader.Parse(decoded.Data).Element("Scene") is not { } section)
                {
                    skipped++;
                    continue;
                }
                var chunk = ReadChunk(section, name, entry.Offset * size, ref invalid, token);
                if (chunk.Instances.Count == 0) continue;
                chunks.Add(chunk);
                total += chunk.Instances.Count;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or
                                       ArgumentException or OverflowException or NotSupportedException)
            {
                skipped++;
            }
            if (total > MaxInstances) throw new InvalidDataException("Scene instance limit exceeded.");
        }
        return new SceneLayout(chunks, skipped, invalid);
    }

    private static Dictionary<string, (ArchiveEntryHandle Handle, Vector3 Offset)> FindChunks(
        IArchiveReader archive, string prefix, string? record, CancellationToken token)
    {
        var result = new Dictionary<string, (ArchiveEntryHandle, Vector3)>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, Vector3 offset, ArchiveEntryHandle? fallback = null)
        {
            if (result.ContainsKey(name)) return;
            var index = archive.FindEntryByPathHash(prefix + name + ".scn");
            if (index >= 0) result.Add(name, (archive.GetEntryHandle(index), offset));
            else if (fallback.HasValue) result.Add(name, (fallback.Value, offset));
            if (result.Count > MaxChunks) throw new InvalidDataException("Scene chunk limit exceeded.");
        }

        Add("preload", Vector3.Zero);
        // Each row is ten 32-bit words printed high nibble first. Bits run from low X to high X.
        // A logical chunk can share its archive row with other coordinates or have no restored name.
        if (record is { Length: 320 * 80 })
        {
            for (var i = 0; i < record.Length; i++)
            {
                if (record[i] == '0') continue;
                token.ThrowIfCancellationRequested();
                if (!int.TryParse(record.AsSpan(i, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
                    continue;
                for (var bit = 0; bit < 4; bit++)
                {
                    if ((bits & (1 << bit)) == 0) continue;
                    var x = ((i % 80) ^ 7) * 4 + bit - 160;
                    var z = i / 80 - 160;
                    Add(FormattableString.Invariant($"{x}_{z}"), new Vector3(x, 0, z));
                }
            }
        }

        // Some archives also contain named chunks absent from the header's mask.
        foreach (var handle in archive.EnumerateEntries())
        {
            token.ThrowIfCancellationRequested();
            var path = handle.Info.Filename.Replace('\\', '/');
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(".scn", StringComparison.OrdinalIgnoreCase)) continue;
            var name = path[prefix.Length..^4];
            if (name.Equals("preload", StringComparison.OrdinalIgnoreCase))
                Add(name, Vector3.Zero, handle);
            else if (name.Split('_') is [var first, var second] &&
                     int.TryParse(first, CultureInfo.InvariantCulture, out var x) &&
                     int.TryParse(second, CultureInfo.InvariantCulture, out var z))
                Add(name, new Vector3(x, 0, z), handle);
        }
        return result;
    }

    private static SceneChunk ReadChunk(XElement scene, string name, Vector3 offset, ref int invalid, CancellationToken token)
    {
        var instances = new List<SceneInstance>();
        var entities = scene.Element("Entities");
        if (entities?.Element("Models") is not { } models) return new SceneChunk(name, instances);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in entities.Element("AllFiles")?.Elements() ?? [])
        {
            var key = file.Name.LocalName;
            if (key.StartsWith("File_", StringComparison.Ordinal) &&
                ResourcePath((string?)file.Attribute("Path")) is { } path &&
                path.EndsWith(".gim", StringComparison.OrdinalIgnoreCase))
                files[key[5..]] = path;
        }

        foreach (var model in models.Elements("model"))
        {
            token.ThrowIfCancellationRequested();
            if (instances.Count >= MaxInstances) throw new InvalidDataException("Chunk instance limit exceeded.");
            files.TryGetValue((string?)model.Attribute("FilePathIndex") ?? "", out var path);
            files.TryGetValue((string?)model.Attribute("LowFilePathIndex") ?? "", out var low);
            path ??= low;
            if (path is null || !TryTransform(model, offset, out var transform))
            {
                invalid++;
                continue;
            }
            ulong.TryParse((string?)model.Attribute("Flag"), CultureInfo.InvariantCulture, out var flags);
            instances.Add(new SceneInstance(path, low, transform, (flags & 1) != 0));
        }
        return new SceneChunk(name, instances);
    }

    private static string? ResourcePath(string? text)
    {
        var path = text?.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(path) || path.Contains(':') || path.Contains('\0') ||
            path.Split('/').Any(part => part is "" or ".." or ".")) return null;
        return path;
    }

    private static bool TryTransform(XElement model, Vector3 offset, out Matrix4x4 transform)
    {
        transform = Matrix4x4.Identity;
        var scale = Vector3.One;
        var position = Vector3.Zero;
        var rotation = Matrix4x4.Identity;
        Span<float> v = stackalloc float[16];
        if ((string?)model.Attribute("Position") is { } p)
        {
            if (!ReadValues(p, v[..3])) return false;
            position = new Vector3(v[0], v[1], v[2]);
        }
        if ((string?)model.Attribute("Scale") is { } s)
        {
            if (!ReadValues(s, v[..3])) return false;
            scale = new Vector3(v[0], v[1], v[2]);
        }
        if ((string?)model.Attribute("Rotation") is { } r)
        {
            if (!ReadValues(r, v)) return false;
            rotation = new Matrix4x4(v[0], v[1], v[2], 0, v[4], v[5], v[6], 0,
                v[8], v[9], v[10], 0, 0, 0, 0, 1);
        }
        transform = Matrix4x4.CreateScale(scale) * rotation * Matrix4x4.CreateTranslation(position + offset);
        return float.IsFinite(transform.GetDeterminant()) && float.IsFinite(transform.Translation.LengthSquared());
    }

    private static bool ReadValues(ReadOnlySpan<char> text, Span<float> values)
    {
        var n = 0;
        text = text.Trim().TrimStart('[').TrimEnd(']');
        foreach (var range in text.Split(','))
        {
            if (n == values.Length || !float.TryParse(text[range],
                    NumberStyles.Float, CultureInfo.InvariantCulture, out values[n]) || !float.IsFinite(values[n]))
                return false;
            n++;
        }
        return n == values.Length;
    }
}

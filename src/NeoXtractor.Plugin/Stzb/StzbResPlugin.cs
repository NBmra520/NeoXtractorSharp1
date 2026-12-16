using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text.Json;
using System.Text.Unicode;
using System.Xml;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.Video.NewBasis;

namespace NeoXtractor.Plugin.Stzb;

public sealed class StzbResPlugin : GamePlugin, IFolderArchiveProvider
{
    public StzbResPlugin()
    {
        RegisterCapability<IFolderArchiveProvider>(this);
        RegisterCapability<IMeshParser>(new StzbMeshParser());
    }

    public override string GameId => "stzb_res";
    public override string DisplayName => "Infinite Borders - Res";

    public override GameConfig CreateConfig() => new() { Name = DisplayName, GameId = GameId };

    public IArchiveReader OpenFolder(string path) =>
        new FolderArchiveReader(path, new StzbResDecoder(), DisplayName);
}

internal sealed class StzbResDecoder : ILooseFileDecoder
{
    private static ReadOnlySpan<byte> BlockMask => [0x8E, 0x50, 0x9F, 0xE8, 0x59, 0x67, 0x91, 0xFB];

    public bool CanDecodeConcurrently => true;

    private enum ProbeResult
    {
        Plain,
        Encrypted,
        Unknown
    }

    public LooseFileResult? Decode(string relativePath, byte[] source)
    {
        var extension = Path.GetExtension(relativePath);
        var format = extension.ToLowerInvariant();
        if (format == ".bin" && Path.GetFileName(relativePath) is "_all_res_file.bin" or "_retro_batch_files.bin")
        {
            format = "stzb-resource-manifest";
        }

        return Probe(format, source, out var decoded) == ProbeResult.Encrypted
            ? new LooseFileResult(decoded!, extension.Length == 0 ? null : extension[1..],
                ArchiveEntryDataFlags.None, ["STZB-RES"])
            : null;
    }

    private static ProbeResult Probe(string format, byte[] source, out byte[]? decoded)
    {
        decoded = null;
        if (source.Length == 0)
        {
            return ProbeResult.Plain;
        }
        if (format is ".dll" or ".dllbp" or ".exe" or ".so" or ".apk" or ".npk" or ".zip")
        {
            return ProbeResult.Unknown;
        }
        if (IsValidatedMedia(source) || MatchesFormat(format, source) || IsText(source))
        {
            return ProbeResult.Plain;
        }
        if (LooksLikeUnwrapped(source))
        {
            return ProbeResult.Unknown;
        }

        Span<byte> header = stackalloc byte[Math.Min(source.Length, 16)];
        source.AsSpan(0, header.Length).CopyTo(header);
        Transform(header, source.Length);
        if (!HasMediaSignature(header) && !HasFormatProbe(format))
        {
            return ProbeResult.Unknown;
        }

        var candidate = (byte[])source.Clone();
        Transform(candidate, source.Length);
        if (!IsValidatedMedia(candidate) &&
            ((format == ".txt" && candidate.Length < 16) || !MatchesFormat(format, candidate)))
        {
            return ProbeResult.Unknown;
        }

        decoded = candidate;
        return ProbeResult.Encrypted;
    }

    private static bool HasFormatProbe(string format) =>
        format is ".txt" or ".csb" or ".plist" or ".json" or ".jpg" or ".jpeg" or
            ".nxsc" or ".cache" or ".nfxo" or ".xml" or ".mtg" or ".nbs" or ".mesh" or
            ".smp" or ".spm" or ".gim" or ".nxmeta" or ".nfx" or ".hlsl" or ".spx" or "stzb-resource-manifest";

    private static bool MatchesFormat(string format, byte[] data) => format switch
    {
        ".txt" => IsText(data),
        ".csb" => IsCsb(data),
        ".jpg" or ".jpeg" => IsJpeg(data),
        ".nxsc" or ".cache" => IsNxsc(format, data),
        ".nfxo" => data.Length >= 12 && data.AsSpan().StartsWith("NFXO\x01\0\0\0"u8),
        ".plist" => IsPlistXml(data),
        ".mtg" or ".gim" => IsXml(data, "NeoX"),
        ".spm" => IsXml(data, "Root"),
        ".xml" => IsXml(data, null),
        ".json" or ".nxmeta" => IsJson(data),
        ".nbs" => IsNbs(data),
        ".mesh" => IsMesh(data),
        ".smp" => IsShaderPackage(data),
        "stzb-resource-manifest" => IsResourceManifest(data),
        ".nfx" or ".hlsl" or ".spx" => IsShaderText(data),
        _ => false
    };

    private static bool IsCsb(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
        {
            return false;
        }
        var root = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if ((root & 3) != 0 || root < 8 || root > data.Length - 4)
        {
            return false;
        }
        var vtable = (long)root - BinaryPrimitives.ReadInt32LittleEndian(data[(int)root..]);
        if (vtable < 4 || vtable > data.Length - 4)
        {
            return false;
        }
        var table = data[(int)vtable..];
        var vtableSize = BinaryPrimitives.ReadUInt16LittleEndian(table);
        var objectSize = BinaryPrimitives.ReadUInt16LittleEndian(table[2..]);
        if (vtableSize < 6 || vtableSize > 256 || (vtableSize & 1) != 0 ||
            vtableSize > table.Length || objectSize <= 4 || objectSize > data.Length - root ||
            (vtable + vtableSize > root && root + (long)objectSize > vtable))
        {
            return false;
        }
        var hasField = false;
        for (var i = 4; i < vtableSize; i += 2)
        {
            var field = BinaryPrimitives.ReadUInt16LittleEndian(table[i..]);
            hasField |= field != 0;
            if (field != 0 && (field < 4 || field >= objectSize))
            {
                return false;
            }
        }
        return hasField;
    }

    private static bool IsNxsc(string format, ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || !data.StartsWith("NXSC"u8))
        {
            return false;
        }
        var version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var variant = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        return format == ".nxsc" ? version == 1 && variant == 3 : version == 0 && variant <= 1;
    }

    private static bool IsXml(byte[] data, string? root)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null
            });
            if (reader.MoveToContent() != XmlNodeType.Element ||
                (root != null && reader.Name != root))
            {
                return false;
            }
            if (root == "plist" && (reader.IsEmptyElement ||
                !reader.Read() || reader.MoveToContent() != XmlNodeType.Element))
            {
                return false;
            }
            while (reader.Read())
            {
            }
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool IsPlistXml(byte[] data)
    {
        if (IsXml(data, "plist"))
        {
            return true;
        }

        // This build writes a self-closing DOCTYPE. Normalize only the validation copy.
        var declaration = """<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"/>"""u8;
        var offset = data.AsSpan(0, Math.Min(data.Length, 512)).IndexOf(declaration);
        if (offset < 0 || (offset > 0 && data[offset - 1] != (byte)'\n'))
        {
            return false;
        }
        var slash = offset + declaration.Length - 2;
        var probe = new byte[data.Length - 1];
        data.AsSpan(0, slash).CopyTo(probe);
        data.AsSpan(slash + 1).CopyTo(probe.AsSpan(slash));
        return IsXml(probe, "plist");
    }

    private static bool IsJson(byte[] data)
    {
        try
        {
            var bytes = data.AsMemory();
            if (bytes.Span.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
            {
                bytes = bytes[3..];
            }
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsNbs(byte[] data)
    {
        if (data.Length < 32 || data[0] != 3)
        {
            return false;
        }
        try
        {
            return Nbs.Parse(data).FrameCount > 0;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool IsMesh(byte[] data)
    {
        if (data.Length < 16 || !data.AsSpan().StartsWith<byte>([0x34, 0x80, 0xC8, 0xBB]))
        {
            return false;
        }
        try
        {
            return new StzbMeshParser().Parse(data).VertexCount > 0;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    private static bool IsShaderPackage(byte[] data)
    {
        if (data.Length < 30 || !data.AsSpan().StartsWith("PK\x03\x04"u8))
        {
            return false;
        }
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            return zip.Entries.Count > 0 && zip.Entries.Any(entry => entry.Length > 0);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsResourceManifest(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            return false;
        }
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count == 0 || count > 1_000_000 || count > (data.Length - 4) / 8)
        {
            return false;
        }
        var entries = data[4..];
        for (var i = 0; i < count; i++)
        {
            if (entries.Length < 3)
            {
                return false;
            }
            var length = BinaryPrimitives.ReadUInt16LittleEndian(entries[1..]);
            entries = entries[3..];
            if (length < 5 || length > 4096 || length > entries.Length ||
                !entries.StartsWith("res/"u8) || !IsText(entries[..length]))
            {
                return false;
            }
            entries = entries[length..];
        }
        return entries.IsEmpty;
    }

    private static bool IsShaderText(ReadOnlySpan<byte> bytes) =>
        bytes.Contains((byte)'{') && bytes.Contains((byte)'}') && bytes.Contains((byte)';') && IsText(bytes);

    private static void Transform(Span<byte> data, int fullLength)
    {
        var blockEnd = fullLength & ~7;
        var mask = BlockMask;
        for (var i = 0; i < data.Length; i++)
        {
            data[i] ^= i < blockEnd ? mask[i & 7] : (byte)0xE1;
        }
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> Ktx1Signature => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> Ktx2Signature => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool HasMediaSignature(ReadOnlySpan<byte> data) =>
        data.StartsWith(PngSignature) || data.StartsWith(Ktx1Signature) || data.StartsWith(Ktx2Signature) ||
        (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8));

    // A recognizable raw header is enough to preserve even a damaged input.
    private static bool LooksLikeUnwrapped(ReadOnlySpan<byte> data) =>
        HasMediaSignature(data) || data.StartsWith<byte>([0xFF, 0xD8, 0xFF]) ||
        data.StartsWith("MZ"u8) || data.StartsWith<byte>([0x7F, 0x45, 0x4C, 0x46]) ||
        data.StartsWith<byte>([0x50, 0x4B, 0x03, 0x04]) ||
        data.StartsWith<byte>([0x50, 0x4B, 0x05, 0x06]);

    private static bool IsValidatedMedia(ReadOnlySpan<byte> data) =>
        data.StartsWith(PngSignature) ? IsPng(data) :
        data.StartsWith(Ktx1Signature) ? IsKtx1(data) :
        data.StartsWith(Ktx2Signature) ? IsKtx2(data) :
        data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8) && IsBmff(data);

    private static bool IsPng(ReadOnlySpan<byte> data)
    {
        var chunks = data[8..];
        if (chunks.Length < 25 || BinaryPrimitives.ReadUInt32BigEndian(chunks) != 13 ||
            !chunks[4..8].SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadUInt32BigEndian(chunks[8..]) == 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(chunks[12..]) == 0)
        {
            return false;
        }
        var hasImage = false;
        while (chunks.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12)
            {
                return false;
            }
            var end = (int)length + 8;
            if (Crc32.HashToUInt32(chunks[4..end]) != BinaryPrimitives.ReadUInt32BigEndian(chunks[end..]))
            {
                return false;
            }
            hasImage |= chunks[4..8].SequenceEqual("IDAT"u8);
            if (chunks[4..8].SequenceEqual("IEND"u8))
            {
                return hasImage && length == 0 && chunks.Length == 12;
            }
            chunks = chunks[(end + 4)..];
        }
        return false;
    }

    private static bool IsKtx1(ReadOnlySpan<byte> data)
    {
        if (data.Length < 68 || BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != 0x04030201 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[36..]) == 0)
        {
            return false;
        }
        var faces = BinaryPrimitives.ReadUInt32LittleEndian(data[52..]);
        var levels = BinaryPrimitives.ReadUInt32LittleEndian(data[56..]);
        var metadata = BinaryPrimitives.ReadUInt32LittleEndian(data[60..]);
        if (faces is not (1 or 6) || levels > 32 || metadata > data.Length - 68 || (metadata & 3) != 0)
        {
            return false;
        }
        var images = data[(64 + (int)metadata)..];
        for (var i = 0; i < Math.Max(1, levels); ++i)
        {
            if (images.Length < 4)
            {
                return false;
            }
            var size = BinaryPrimitives.ReadUInt32LittleEndian(images);
            var padded = (((ulong)size + 3) & ~3UL) * faces;
            if (size == 0 || padded > (ulong)(images.Length - 4))
            {
                return false;
            }
            images = images[(4 + (int)padded)..];
        }
        return images.IsEmpty;
    }

    private static bool IsKtx2(ReadOnlySpan<byte> data)
    {
        if (data.Length < 104 || BinaryPrimitives.ReadUInt32LittleEndian(data[20..]) == 0)
        {
            return false;
        }
        var faces = BinaryPrimitives.ReadUInt32LittleEndian(data[36..]);
        var levels = Math.Max(1, BinaryPrimitives.ReadUInt32LittleEndian(data[40..]));
        if (faces is not (1 or 6) || levels > 32 || 80 + 24 * levels > data.Length)
        {
            return false;
        }
        var dfdOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[48..]);
        var dfdLength = BinaryPrimitives.ReadUInt32LittleEndian(data[52..]);
        if (dfdOffset < 80 + 24 * levels || dfdLength < 4 || (ulong)dfdOffset + dfdLength > (ulong)data.Length)
        {
            return false;
        }
        for (var i = 0; i < levels; i++)
        {
            var index = data[(80 + 24 * i)..];
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(index);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(index[8..]);
            if (offset < (ulong)dfdOffset + dfdLength || offset > (ulong)data.Length ||
                size == 0 || size > (ulong)data.Length - offset)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsBmff(ReadOnlySpan<byte> boxes)
    {
        var first = true;
        var hasMovie = false;
        var hasData = false;
        while (boxes.Length >= 8)
        {
            ulong length = BinaryPrimitives.ReadUInt32BigEndian(boxes);
            var type = boxes[4..8];
            var header = 8;
            if (length == 1)
            {
                if (boxes.Length < 16)
                {
                    return false;
                }
                length = BinaryPrimitives.ReadUInt64BigEndian(boxes[8..]);
                header = 16;
            }
            else if (length == 0 && !first)
            {
                length = (ulong)boxes.Length;
            }
            if (length < (ulong)header || length > (ulong)boxes.Length)
            {
                return false;
            }
            if (first && (!type.SequenceEqual("ftyp"u8) || length < (ulong)(header + 8) ||
                          (length - (ulong)header) % 4 != 0))
            {
                return false;
            }
            hasMovie |= type.SequenceEqual("moov"u8) && length > (ulong)header;
            hasData |= type.SequenceEqual("mdat"u8) && length > (ulong)header;
            boxes = boxes[(int)length..];
            first = false;
        }
        return boxes.IsEmpty && hasMovie && hasData;
    }

    private static bool IsJpeg(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith<byte>([0xFF, 0xD8, 0xFF]) || !data.EndsWith<byte>([0xFF, 0xD9]))
        {
            return false;
        }
        var hasFrame = false;
        var segments = data[2..];
        while (segments.Length >= 4 && segments[0] == 0xFF)
        {
            if (segments[1] == 0xFF)
            {
                segments = segments[1..];
                continue;
            }
            var marker = segments[1];
            var length = BinaryPrimitives.ReadUInt16BigEndian(segments[2..]);
            if (length < 2 || length > segments.Length - 2)
            {
                return false;
            }
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3)
            {
                hasFrame |= length >= 8 && BinaryPrimitives.ReadUInt16BigEndian(segments[5..]) > 0 &&
                    BinaryPrimitives.ReadUInt16BigEndian(segments[7..]) > 0;
            }
            if (marker == 0xDA)
            {
                return hasFrame && length >= 6 && segments.Length > length + 4;
            }
            segments = segments[(2 + length)..];
        }
        return false;
    }

    private static bool IsText(ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            if (value < 32 && value is not (9 or 10 or 13))
            {
                return false;
            }
        }
        return Utf8.IsValid(data);
    }
}

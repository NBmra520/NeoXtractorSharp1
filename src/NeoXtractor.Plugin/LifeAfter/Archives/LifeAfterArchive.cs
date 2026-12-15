using System.Collections.Concurrent;
using System.IO.Compression;
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using static NeoXtractor.Plugin.LifeAfter.Archives.LifeAfterFormat;

namespace NeoXtractor.Plugin.LifeAfter.Archives;

internal sealed class LifeAfterArchive(
    string path, FileStream stream, string archiveType, IReadOnlyList<LifeAfterEntry> entries, bool scripts)
    : IIndexedArchiveReader
{
    private readonly SafeFileHandle _file = stream.SafeFileHandle;
    private readonly ConcurrentDictionary<int, ArchiveEntry> _loaded = new();

    public string FilePath { get; } = path;
    public string ArchiveType { get; } = archiveType;
    public int FileCount => entries.Count;
    public bool CanDecodeConcurrently => true;

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    public ArchiveEntryInfo GetEntryInfo(int index)
    {
        var row = entries[index];
        return new ArchiveEntryInfo(row.Name, row.Id, row.Offset, row.StoredLength, row.DecodedLength,
            row.CompressionName, scripts ? "SCRIPT PROBE" : "NONE", row.StoredHash.ToString("X8"));
    }

    public bool IsEntryLoaded(int index) => _loaded.ContainsKey(index);

    public bool HasEntryData(int index) => FindEntryById(index) is { DataReleased: false };

    public void ReleaseEntryData(int index) => FindEntryById(index)?.ReleaseData();

    public ArchiveEntry? FindEntryById(int index) => _loaded.GetValueOrDefault(index);

    public void PublishEntry(int index, ArchiveEntry entry) => _loaded[index] = entry;

    public ArchiveEntry LoadEntry(int index)
    {
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    public ArchiveEntry DecodeEntry(int index)
    {
        var row = entries[index];
        if (row.StoredLength > Array.MaxLength || row.DecodedLength > Array.MaxLength)
        {
            throw new InvalidDataException($"LifeAfter entry {row.Name} exceeds the supported payload size.");
        }

        if (row.HasGpkFileHeader)
        {
            ValidateFileHeader(row);
        }

        var stored = new byte[(int)row.StoredLength];
        ReadExactly(_file, stored, row.Offset);
        CheckHash(stored, row.StoredHash, "stored payload", row.Id);

        var decoded = DecodeOuter(row, stored);
        CheckHash(decoded, row.DecodedHash, "outer decoded payload", row.Id);
        var filename = scripts ? LifeAfterScript.Read(ref decoded, row.Id) : null;
        var flags = filename is null && !Detection.IsBinary(decoded)
            ? ArchiveEntryDataFlags.Text : ArchiveEntryDataFlags.None;
        var extension = filename is null ? Detection.GetExt(decoded, flags) : "marshal";
        var hasDecodedView = !ReferenceEquals(decoded, stored);
        var entry = new ArchiveEntry
        {
            Filename = row.Name + "." + extension,
            Extension = extension,
            SourceExtension = hasDecodedView ? "bin" : extension,
            FileSignature = row.Id,
            FileOffset = row.Offset,
            FileLength = row.StoredLength,
            FileOriginalLength = row.DecodedLength,
            IndexHash = row.StoredHash.ToString("X8"),
            Data = decoded,
            SourceData = hasDecodedView ? stored : null,
            HasDecodedView = hasDecodedView,
            DataFlags = flags,
            State = ArchiveEntryState.Cached,
        };
        if (filename is not null)
        {
            entry.FormatMetadata["co_filename"] = filename;
        }

        return entry;
    }

    private void ValidateFileHeader(LifeAfterEntry row)
    {
        Span<byte> header = stackalloc byte[LifeAfterIndex.GpkFileHeaderSize];
        ReadExactly(_file, header, row.Offset - header.Length);
        if (UInt32(header, 0) != row.StoredLength || UInt32(header, 4) != row.DecodedLength ||
            UInt32(header, 8) != row.StoredHash || UInt32(header, 12) != row.DecodedHash ||
            UInt32(header, 16) != row.CompressionField)
        {
            throw new InvalidDataException($"LifeAfter GPK entry {row.Name} file header does not match the index.");
        }
    }

    private static byte[] DecodeOuter(LifeAfterEntry row, byte[] stored)
    {
        if (row.Compression == 0)
        {
            if (row.StoredLength != row.DecodedLength)
            {
                throw new InvalidDataException($"LifeAfter entry {row.Name} has mismatched uncompressed lengths.");
            }
            return stored;
        }

        if (row.Compression == 2)
        {
            var result = new byte[(int)row.DecodedLength];
            if (LZ4Codec.Decode(stored, result) != result.Length)
            {
                throw new InvalidDataException($"LifeAfter entry {row.Name} LZ4 output does not match its declared length.");
            }
            return result;
        }

        using var input = new MemoryStream(stored, writable: false);
        using Stream decompressed = row.Compression switch
        {
            1 => new ZLibStream(input, CompressionMode.Decompress),
            12 => new ZstdSharp.DecompressionStream(input),
            _ => throw new InvalidDataException($"Unsupported LifeAfter compression {row.Compression} for entry {row.Name}."),
        };
        var decoded = new byte[(int)row.DecodedLength];
        if (decompressed.ReadAtLeast(decoded, decoded.Length, throwOnEndOfStream: false) != decoded.Length ||
            decompressed.ReadByte() != -1)
        {
            throw new InvalidDataException($"LifeAfter entry {row.Name} output does not match its declared length.");
        }
        return decoded;
    }

    public void Dispose()
    {
        stream.Dispose();
        _loaded.Clear();
    }
}

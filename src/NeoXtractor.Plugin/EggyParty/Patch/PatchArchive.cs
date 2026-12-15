using System.Collections.Concurrent;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;
using NeoXtractor.Plugin.EggyParty.Npk;

namespace NeoXtractor.Plugin.EggyParty.Patch;

internal sealed class PatchArchive(string filePath, string archiveType, List<PatchEntry> entries) : IIndexedArchiveReader
{
    private static readonly EggyPartyNpkExtension NpkExtension = new();
    private readonly ConcurrentDictionary<int, ArchiveEntry> _loaded = new();

    public string FilePath { get; } = filePath;
    public string ArchiveType { get; } = archiveType;
    public int FileCount => entries.Count;
    public bool CanDecodeConcurrently => true;

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    public ArchiveEntryInfo GetEntryInfo(int index)
    {
        var row = entries[index];
        var compression = new CompressionType(row.Compression);
        var encryption = row.Encryption == 0 ? "NONE" : $"UNKNOWN({row.Encryption})";
        return new ArchiveEntryInfo(row.Path, row.Signature, row.Offset, row.StoredSize, row.DecodedSize,
            compression.ToString(), encryption, string.Empty);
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
        var entry = new ArchiveEntry
        {
            Filename = row.Path,
            FileSignature = row.Signature,
            FileOffset = row.Offset,
            FileLength = row.StoredSize,
            FileOriginalLength = row.DecodedSize,
            Data = ReadPayload(row),
            State = ArchiveEntryState.Cached,
        };

        NpkPayloadProcessing.Process(entry, row.Path,
            (resource, path) => NpkExtension.UnwrapPayload(resource.FileSignature, path, resource.Data));
        if (string.IsNullOrEmpty(Path.GetExtension(entry.Filename)))
        {
            entry.Filename = Path.ChangeExtension(entry.Filename, entry.Extension);
        }
        return entry;
    }

    private static byte[] ReadPayload(PatchEntry row)
    {
        if (row.Encryption != 0)
        {
            throw new InvalidDataException($"Unsupported patch entry encryption {row.Encryption} for '{row.Path}'.");
        }
        if (row.StoredSize > Array.MaxLength || row.DecodedSize > Array.MaxLength)
        {
            throw new InvalidDataException($"Patch entry '{row.Path}' exceeds the supported payload size.");
        }

        using var stream = SharedFile.OpenRead(row.Shard);
        if (row.Offset > stream.Length || row.StoredSize > stream.Length - row.Offset)
        {
            throw new EndOfStreamException($"Patch entry '{row.Path}' exceeds shard '{row.Shard}'.");
        }
        stream.Position = row.Offset;
        var stored = new byte[(int)row.StoredSize];
        stream.ReadExactly(stored);

        var decoded = (ushort)row.Compression switch
        {
            CompressionType.None => stored,
            CompressionType.Zstandard => InflateZstandard(stored, (int)row.DecodedSize),
            _ => throw new InvalidDataException($"Unsupported patch entry compression {row.Compression} for '{row.Path}'."),
        };
        if (decoded.Length != row.DecodedSize)
        {
            throw new InvalidDataException($"Decoded size mismatch for patch entry '{row.Path}'.");
        }
        return decoded;
    }

    private static byte[] InflateZstandard(byte[] stored, int decodedSize)
    {
        using var input = new MemoryStream(stored);
        using var zstd = new ZstdSharp.DecompressionStream(input);
        using var output = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        var remaining = decodedSize;
        while (remaining > 0)
        {
            var chunk = buffer[..Math.Min(buffer.Length, remaining)];
            zstd.ReadExactly(chunk);
            output.Write(chunk);
            remaining -= chunk.Length;
        }
        if (zstd.ReadByte() != -1)
        {
            throw new InvalidDataException("Patch Zstandard payload exceeds its declared length.");
        }
        return output.ToArray();
    }

    public void Dispose() => _loaded.Clear();
}

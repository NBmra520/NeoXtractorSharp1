using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Plugin.InflaNew;

public sealed class InflaResPlugin : InflaPlugin, IFolderArchiveProvider
{
    public override string GameId => "infla_res";
    public override string DisplayName => "Infinite Lagrange - Res";
    public override GameConfig CreateConfig() => new() { Name = DisplayName };
    public IArchiveReader OpenFolder(string path) => new InflaResArchive(path);
}

internal sealed class InflaResArchive : IArchiveReader
{
    private readonly FileInfo[] _files;
    private readonly ArchiveEntry?[] _cache;

    public InflaResArchive(string path)
    {
        var directory = new DirectoryInfo(path);
        FilePath = directory.FullName;
        _files = directory.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).OrderBy(file => file.FullName, StringComparer.Ordinal).ToArray();
        _cache = new ArchiveEntry?[_files.Length];
    }

    public string FilePath { get; }
    public string ArchiveType => "G86 Res";
    public int FileCount => _files.Length;
    public bool CanDecodeConcurrently => true;

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this, GetInfo);

    private ArchiveEntryInfo GetInfo(int index)
    {
        var file = _files[index];
        var name = Path.GetRelativePath(FilePath, file.FullName).Replace('\\', '/');
        return new ArchiveEntryInfo(name, (ulong)index + 1, 0, file.Length, file.Length, "None", "Auto", "")
        {
            IsLooseFile = true
        };
    }

    public ArchiveEntry DecodeEntry(int index)
    {
        var info = GetInfo(index);
        if (info.StoredLength > Array.MaxLength)
        {
            throw new IOException($"Resource exceeds the in-memory size limit: {info.Filename}");
        }

        var source = SharedFile.ReadAllBytes(_files[index].FullName);
        var encrypted = NeedsDecode(source);
        var data = encrypted ? G86LooseCipher.Decode(source) : source;
        var extension = Path.GetExtension(info.Filename).TrimStart('.');
        var entry = new ArchiveEntry
        {
            Filename = info.Filename,
            FileSignature = info.Signature,
            FileLength = (uint)source.Length,
            FileOriginalLength = (uint)data.Length,
            Data = data,
            SourceData = encrypted ? source : null,
            SourceExtension = extension,
            HasDecodedView = encrypted,
            IsLooseFile = true,
            State = ArchiveEntryState.PrimaryLoad,
            DataFlags = Detection.IsBinary(data) ? ArchiveEntryDataFlags.None : ArchiveEntryDataFlags.Text
        };
        if (extension.Length == 0)
        {
            entry.Extension = Detection.GetExt(data, entry.DataFlags);
        }
        entry.Category = Detection.GetFileCategory(entry.Extension.ToLowerInvariant());
        if (encrypted)
        {
            entry.UnwrapLayers.Add("G86");
        }
        return entry;
    }

    private static bool NeedsDecode(ReadOnlySpan<byte> source)
    {
        // A partial word uses a different tail transform. Probe whole words only.
        var sample = source[..Math.Min(256, source.Length)];
        return sample.Length >= 4 && !Recognized(sample) && Recognized(G86LooseCipher.Decode(sample));
    }

    private static bool Recognized(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47]) ||
            bytes.StartsWith<byte>([0x34, 0x80, 0xC8, 0xBB]) || bytes.StartsWith("NXBI"u8) ||
            bytes.StartsWith("DDS "u8) || bytes.StartsWith("OggS"u8) || bytes.StartsWith("RIFF"u8) ||
            bytes.StartsWith("BKHD"u8) || bytes.StartsWith("NEOXMESH"u8) ||
            bytes.StartsWith<byte>([0xAB, 0x4B, 0x54, 0x58]) || bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF]) ||
            (bytes.Length >= 8 && bytes[4..8].SequenceEqual("ftyp"u8)))
        {
            return true;
        }

        var text = bytes.TrimStart(" \t\r\n"u8);
        if (text.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
        {
            text = text[3..].TrimStart(" \t\r\n"u8);
        }
        if (text.IsEmpty || text[0] is not ((byte)'<' or (byte)'{' or (byte)'['))
        {
            return false;
        }

        foreach (var b in text)
        {
            if (b < 32 && b is not (9 or 10 or 13))
            {
                return false;
            }
        }
        return true;
    }

    public bool IsEntryLoaded(int index) => _cache[index] is not null;
    public bool HasEntryData(int index) => _cache[index] is { DataReleased: false };
    public ArchiveEntry? FindEntryById(int index) => _cache[index];
    public void ReleaseEntryData(int index) => _cache[index]?.ReleaseData();
    public ArchiveEntry LoadEntry(int index) =>
        HasEntryData(index) ? _cache[index]! : _cache[index] = DecodeEntry(index);

    public void PublishEntry(int index, ArchiveEntry entry) => _cache[index] = entry;
    public void Dispose() => Array.Clear(_cache);
}

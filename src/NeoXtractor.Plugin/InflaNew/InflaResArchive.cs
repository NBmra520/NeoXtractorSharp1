using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.InflaNew;

public sealed class InflaResPlugin : InflaPlugin, IFolderArchiveProvider, ILooseFileDecoder
{
    public override string GameId => "infla_res";
    public override string DisplayName => "Infinite Lagrange - Res";
    public override GameConfig CreateConfig() => new() { Name = DisplayName };
    public override IGameSelfTest SelfTest { get; } = new InflaResSelfTest();
    public IArchiveReader OpenFolder(string path) => new InflaResArchive(path);

    /// <inheritdoc />
    public byte[]? DecodeLoose(ReadOnlySpan<byte> source) =>
        G86LooseFile.NeedsDecode(source) ? G86LooseCipher.Decode(source) : null;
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
        var result = G86LooseFile.Apply(source);
        var data = result.Data;
        var extension = Path.GetExtension(info.Filename).TrimStart('.');
        var entry = new ArchiveEntry
        {
            Filename = info.Filename,
            FileSignature = info.Signature,
            FileLength = (uint)source.Length,
            FileOriginalLength = (uint)data.Length,
            Data = data,
            SourceData = result.Changed ? source : null,
            SourceExtension = extension,
            HasDecodedView = result.Changed,
            IsLooseFile = true,
            State = ArchiveEntryState.PrimaryLoad,
            DataFlags = Detection.IsBinary(data) ? ArchiveEntryDataFlags.None : ArchiveEntryDataFlags.Text
        };
        if (result.Unpacked)
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Nxs3Packed;
        }
        if (result.Unpacked || extension.Length == 0)
        {
            entry.Extension = Detection.GetExt(data, entry.DataFlags);
        }
        entry.Category = Detection.GetFileCategory(entry.Extension.ToLowerInvariant());
        if (result.Cipher)
        {
            entry.UnwrapLayers.Add("G86");
        }
        if (result.Unpacked)
        {
            entry.UnwrapLayers.Add("NXS3");
        }
        return entry;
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

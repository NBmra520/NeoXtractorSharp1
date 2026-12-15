using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core.Archives;

public sealed class FolderArchiveReader : IIndexedArchiveReader, IRawEntrySource
{
    private readonly ILooseFileDecoder? _decoder;
    private readonly string _root;
    private readonly FileInfo[] _files;
    private readonly ArchiveEntry?[] _cache;

    public FolderArchiveReader(string path, ILooseFileDecoder? decoder = null, string archiveType = "Resource Folder")
    {
        _decoder = decoder;
        ArchiveType = archiveType;
        FilePath = Path.GetFullPath(path);
        _root = FilePath;
        _files = new DirectoryInfo(FilePath).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).OrderBy(file => file.FullName, StringComparer.Ordinal).ToArray();
        _cache = new ArchiveEntry?[_files.Length];
    }

    internal FolderArchiveReader(FileInfo file, ILooseFileDecoder decoder)
    {
        _decoder = decoder;
        ArchiveType = "Loose File";
        FilePath = file.FullName;
        _root = file.DirectoryName!;
        _files = [file];
        _cache = new ArchiveEntry?[1];
    }

    public string FilePath { get; }
    public string SourceFolder => _root;
    public string ArchiveType { get; }
    public int FileCount => _files.Length;
    public bool CanDecodeConcurrently => _decoder?.CanDecodeConcurrently ?? true;

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    public ArchiveEntryInfo GetEntryInfo(int index)
    {
        var file = _files[index];
        var name = Path.GetRelativePath(_root, file.FullName).Replace('\\', '/');
        return new ArchiveEntryInfo(name, (ulong)index + 1, 0, file.Length, file.Length, "None", "Auto", "")
        {
            IsLooseFile = true
        };
    }

    public ArchiveEntry DecodeEntry(int index) => ReadEntry(index, decode: true);

    public ArchiveEntry ReadRaw(int index) => ReadEntry(index, decode: false);

    private ArchiveEntry ReadEntry(int index, bool decode)
    {
        var info = GetEntryInfo(index);
        if (info.StoredLength > Array.MaxLength)
        {
            throw new IOException($"Resource exceeds the in-memory size limit: {info.Filename}");
        }

        var source = SharedFile.ReadAllBytes(_files[index].FullName);
        var extension = Path.GetExtension(info.Filename).TrimStart('.');
        var result = decode ? _decoder?.Decode(info.Filename, source) : null;
        var data = result?.Data ?? source;
        var entry = new ArchiveEntry
        {
            Filename = info.Filename,
            FileSignature = info.Signature,
            FileLength = (uint)source.Length,
            FileOriginalLength = (uint)data.Length,
            Data = data,
            SourceData = result is not null ? source : null,
            SourceExtension = extension,
            HasDecodedView = result is not null,
            IsLooseFile = true,
            State = ArchiveEntryState.PrimaryLoad,
            DataFlags = Detection.IsBinary(data) ? ArchiveEntryDataFlags.None : ArchiveEntryDataFlags.Text
        };
        if (result is not null)
        {
            entry.DataFlags |= result.Flags;
            entry.UnwrapLayers.AddRange(result.UnwrapLayers);
            entry.Extension = string.IsNullOrEmpty(result.Extension)
                ? Detection.GetExt(data, entry.DataFlags) : result.Extension;
        }
        else if (decode && extension.Length == 0)
        {
            entry.Extension = Detection.GetExt(data, entry.DataFlags);
        }
        entry.Category = Detection.GetFileCategory(entry.Extension.ToLowerInvariant());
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

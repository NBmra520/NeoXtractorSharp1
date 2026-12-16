using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core.Archives;

public sealed class FolderArchiveReader : IIndexedArchiveReader, IRawEntrySource, IArchiveEntryScanner
{
    private readonly ILooseFileDecoder? _decoder;
    private readonly string _root;
    private readonly FileInfo[] _files;
    private readonly ArchiveEntryCache _cache = new();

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
    }

    internal FolderArchiveReader(FileInfo file, ILooseFileDecoder decoder)
    {
        _decoder = decoder;
        ArchiveType = "Loose File";
        FilePath = file.FullName;
        _root = file.DirectoryName!;
        _files = [file];
    }

    public string FilePath { get; }
    public string SourceFolder => _root;
    public string ArchiveType { get; }
    public int FileCount => _files.Length;
    public bool CanReloadEntries => true;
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

    ArchiveEntry IArchiveEntryScanner.ScanEntry(int index) => ReadEntry(index, decode: true, scan: true);

    private ArchiveEntry ReadEntry(int index, bool decode, bool scan = false)
    {
        var info = GetEntryInfo(index);
        var extension = Path.GetExtension(info.Filename).TrimStart('.');
        var entry = new ArchiveEntry
        {
            Filename = info.Filename,
            FileSignature = info.Signature,
            SourceExtension = extension,
            IsLooseFile = true,
            State = ArchiveEntryState.PrimaryLoad,
        };

        byte[] source;
        using (var stream = SharedFile.OpenRead(_files[index].FullName, FileOptions.SequentialScan))
        {
            var length = stream.Length;
            if (length > Array.MaxLength)
            {
                throw new IOException($"Resource exceeds the in-memory size limit: {info.Filename}");
            }
            entry.FileLength = (uint)length;
            if (scan && _decoder is null && extension.Length == 0 && length > Detection.BinarySampleSize)
            {
                Span<byte> sample = stackalloc byte[Detection.BinarySampleSize];
                if (RandomAccess.Read(stream.SafeFileHandle, sample, 0) == sample.Length &&
                    Detection.ScanTexture(sample, complete: false) is { } texture)
                {
                    entry.FileOriginalLength = entry.FileLength;
                    entry.Extension = texture;
                    entry.Category = Detection.GetFileCategory(texture);
                    entry.ReleaseData();
                    return entry;
                }
            }

            source = GC.AllocateUninitializedArray<byte>((int)length);
            stream.ReadExactly(source);
        }

        var result = decode ? _decoder?.Decode(info.Filename, source) : null;
        var data = result?.Data ?? source;
        entry.FileOriginalLength = (uint)data.Length;
        entry.Data = data;
        entry.SourceData = result is not null ? source : null;
        entry.HasDecodedView = result is not null;
        entry.DataFlags = Detection.IsBinary(data) ? ArchiveEntryDataFlags.None : ArchiveEntryDataFlags.Text;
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

    public bool IsEntryLoaded(int index) => _cache.Find(index) is not null;
    public bool HasEntryData(int index) => _cache.Find(index) is { DataReleased: false };
    public ArchiveEntry? FindEntryById(int index) => _cache.Find(index);
    public void ReleaseEntryData(int index) => _cache.Release(index);

    public ArchiveEntry LoadEntry(int index)
    {
        if (_cache.Find(index) is { DataReleased: false } cached)
        {
            return cached;
        }
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    public void PublishEntry(int index, ArchiveEntry entry) => _cache.Publish(index, entry);
    public void Dispose() => _cache.Clear();
}

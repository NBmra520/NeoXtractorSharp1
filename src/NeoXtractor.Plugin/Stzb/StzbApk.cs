using System.IO.Compression;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;

namespace NeoXtractor.Plugin.Stzb;

internal sealed class StzbApkProvider : IArchiveProvider
{
    public IReadOnlyList<string> FileExtensions { get; } = Array.AsReadOnly([".apk"]);

    public IArchiveReader? TryOpen(string path, ReadOnlySpan<byte> magic)
    {
        if (!magic.SequenceEqual("PK\x03\x04"u8) || !path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var file = SharedFile.OpenRead(path);
        ZipArchive? zip = null;
        try
        {
            zip = new ZipArchive(file, ZipArchiveMode.Read);
            if (zip.GetEntry("META-INF/G10_KEYS.SF") is null || zip.GetEntry("assets/assembly.npk") is null)
            {
                zip.Dispose();
                return null;
            }

            return new StzbApk(path, zip);
        }
        catch
        {
            zip?.Dispose();
            file.Dispose();
            throw;
        }
    }
}

internal sealed class StzbApk : IIndexedArchiveReader
{
    private readonly ZipArchive _zip;
    private readonly Lock _readLock = new();
    private readonly List<NpkFile> _packages = [];
    private readonly List<(NpkFile Package, int Index)> _rows = [];
    private readonly List<ZipArchiveEntry> _resources = [];
    private readonly ArchiveEntryCache _cache = new();

    public StzbApk(string path, ZipArchive zip)
    {
        FilePath = path;
        _zip = zip;
        var manifest = zip.GetEntry("assets/res/" + StzbPaths.Manifest);

        using var stream = manifest?.Open();
        var extension = new StzbPackage(stream is null ? new Dictionary<uint, string>() : StzbPaths.Read(stream));
        try
        {
            foreach (var item in zip.Entries)
            {
                if (item.FullName.StartsWith("assets/res/", StringComparison.Ordinal) && item.Name.Length > 0)
                {
                    _resources.Add(item);
                }
                else if (item.FullName.StartsWith("assets/", StringComparison.Ordinal) &&
                    item.FullName.AsSpan(7).SequenceEqual(item.Name) && item.Name.EndsWith(".npk", StringComparison.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(item.Name);
                    var package = NpkFile.OpenEmbedded(name, item.Open(), _readLock, extension);
                    _packages.Add(package);
                    for (var i = 0; i < package.FileCount; i++)
                    {
                        _rows.Add((package, i));
                    }
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string FilePath { get; }
    public string ArchiveType => "STZB APK";
    public int FileCount => _rows.Count + _resources.Count;
    public bool CanDecodeConcurrently => _packages.All(package => package.CanDecodeConcurrently);
    public bool CanReloadEntries => true;

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    public ArchiveEntryInfo GetEntryInfo(int index)
    {
        if (index < _rows.Count)
        {
            var (package, row) = _rows[index];
            var info = package.GetEntryInfo(row);
            return info with { Filename = package.FilePath + "/" + info.Filename };
        }

        var item = _resources[index - _rows.Count];
        return new ArchiveEntryInfo(item.FullName[7..], (ulong)index, 0, item.CompressedLength, item.Length,
            item.CompressionMethod.ToString(), "None", item.Crc32.ToString("x8"));
    }

    public ArchiveEntry DecodeEntry(int index)
    {
        if (index < _rows.Count)
        {
            var (package, row) = _rows[index];
            var entry = package.DecodeEntry(row);
            entry.Filename = package.FilePath + "/" + entry.Filename;
            return entry;
        }

        var item = _resources[index - _rows.Count];
        var info = GetEntryInfo(index);
        if (item.Length > Array.MaxLength)
        {
            throw new InvalidDataException($"APK resource too large: {item.FullName}");
        }
        var data = new byte[(int)item.Length];
        lock (_readLock)
        {
            using var stream = item.Open();
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1 || System.IO.Hashing.Crc32.HashToUInt32(data) != item.Crc32)
            {
                throw new InvalidDataException($"Invalid APK resource: {item.FullName}");
            }
        }

        return new ArchiveEntry
        {
            Filename = info.Filename,
            FileSignature = info.Signature,
            FileLength = (uint)item.CompressedLength,
            FileOriginalLength = (uint)data.Length,
            Data = data,
            Category = Detection.GetFileCategory(Path.GetExtension(item.Name).TrimStart('.')),
            State = ArchiveEntryState.Cached
        };
    }

    public ArchiveEntry LoadEntry(int index)
    {
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    public void PublishEntry(int index, ArchiveEntry entry) => _cache.Publish(index, entry);
    public ArchiveEntry? FindEntryById(int index) => _cache.Find(index);
    public bool IsEntryLoaded(int index) => _cache.Find(index) is not null;
    public bool HasEntryData(int index) => _cache.Find(index) is { DataReleased: false };
    public void ReleaseEntryData(int index) => _cache.Release(index);

    public void Dispose()
    {
        foreach (var package in _packages)
        {
            package.Dispose();
        }
        _cache.Clear();
        _zip.Dispose();
    }
}

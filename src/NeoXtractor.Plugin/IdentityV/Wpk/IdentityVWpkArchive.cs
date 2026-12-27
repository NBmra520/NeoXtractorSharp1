using System.IO.Hashing;
using System.Text;
using NeoXtractor.Core.Animation;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Audio.Wwise.Mapping;
using NeoXtractor.Plugin.IdentityV.Id5Mapping;
using NeoXtractor.Plugin.IdentityV.Skins;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Core.VFSHashTable;
using NeoXtractor.Core.Wpk;

namespace NeoXtractor.Plugin.IdentityV.Wpk;

/// <summary>Shows the full selected IDX or only the rows of a selected WPK.</summary>
public sealed class IdentityVWpkArchive : IPathMappedArchive, IArchiveEntryScanner, IArchiveDependencySource, IArchiveAudioEventSource
{
    private const string Game = "identity_v";
    private readonly Lock _gate = new();
    private readonly ReaderWriterLockSlim _lifetime = new();
    private readonly IdxWpkFile _primary;
    internal IdentityVPackageMap Packages { get; }
    private readonly uint? _package;
    private readonly IDependencyMountSession<string, IdxWpkFile> _catalogs =
        new DependencyMountSession<string, IdxWpkFile>(StringComparer.Ordinal, cacheMisses: true);
    private readonly Dictionary<IdxWpkFile, ExactLookup> _lookups = [];
    private readonly ArchiveEntryCache _cache = new();
    private readonly HashSet<string> _mounted = new(StringComparer.Ordinal);
    private List<Row> _rows;
    private Dictionary<int, int> _visible;
    private IReadOnlyList<string>? _selectedNameTables;
    private bool _disposed;
    private WwiseArchiveEventResolver? _eventAudio;
    private IdxWpkFile? _audioCatalog;

    private sealed record Row(int? Source, ArchiveEntryInfo Info);
    public string FilePath { get; }
    public string ArchiveType => _package.HasValue ? "Identity V WPK" : _primary.ArchiveType;
    public string? IndexPath => _primary.IndexPath;
    public string? GameId => Game;
    public IGameMappingSupport? Mapping => _primary.Mapping;
    public bool CanDecodeConcurrently => true;
    public int FileCount => _rows.Count;
    public long IndexVersion { get; private set; }
    public bool HasCompanionIndex => IndexPath is not null;

    public IReadOnlyList<string> MountedDependencyPackages
    {
        get
        {
            lock (_gate) return _mounted.Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();
        }
    }

    public IdentityVWpkArchive(string path, bool restorePaths = true)
        : this(path, restorePaths, null) { }

    // A non-null merge option denotes a directly selected IDX, including all package IDs.
    internal IdentityVWpkArchive(string path, bool restorePaths, bool? mergeCounterpart)
    {
        FilePath = Path.GetFullPath(path);
        Packages = new IdentityVPackageMap(FilePath, mergeCounterpart == true);
        var matched = mergeCounterpart.HasValue ? null : FindPrimaryIndex(FilePath);
        _primary = matched?.Reader ?? new IdxWpkFile(FilePath, mergeCounterpart ?? false, gameId: Game);
        _package = matched?.PackageId;
        _rows = _primary.EnumerateEntries().Select((handle, index) => (handle, index))
            .Where(row => !_package.HasValue || _primary.GetPackageId(row.index) == _package)
            .Select(row => new Row(row.index, row.handle.Info)).ToList();
        _visible = IndexVisible(_rows);
        try
        {
            if (restorePaths && HasCompanionIndex) ApplyPathMapping();
            if (!HasCompanionIndex)
                Log.Warning("No verified companion IDX for selected WPK; external resources will not be mounted.");
        }
        catch
        {
            _primary.Dispose();
            throw;
        }
    }

    private static (IdxWpkFile Reader, uint PackageId)? FindPrimaryIndex(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        var filename = Path.GetFileName(path);
        using var wpk = SharedFile.OpenRead(path);
        if (!ReadMagic(wpk, WpkConstants.WpkMagic))
            throw new InvalidDataException("Select an FKPW WPK package.");

        (IdxWpkFile Reader, uint PackageId)? match = null;
        try
        {
            foreach (var sidecar in Directory.EnumerateFiles(parent))
            {
                if (!Path.GetExtension(sidecar).Equals(".idx", StringComparison.OrdinalIgnoreCase) ||
                    WpkPathResolver.ParseWpkSuffix(filename, Path.GetFileNameWithoutExtension(sidecar)) is not { } pkg ||
                    WpkPathResolver.IsSlotFilePkg(pkg)) continue;
                IdxWpkFile? candidate = null;
                try
                {
                    using (var probe = SharedFile.OpenRead(sidecar))
                        if (!ReadMagic(probe, WpkConstants.IdxMagic)) continue;
                    candidate = new IdxWpkFile(sidecar, gameId: Game);
                    var evidence = candidate.EnumerateEntries().Select((handle, index) => (handle, index))
                        .Where(row => candidate.GetPackageId(row.index) == pkg).Take(3).ToArray();
                    if (candidate.Mode != "idx" || evidence.Length == 0 ||
                        !evidence.All(row => MatchesRecord(row.handle.Info, wpk))) continue;
                    if (match is not null)
                    {
                        match.Value.Reader.Dispose();
                        match = null;
                        return null; // Do not guess when two sidecars match this WPK.
                    }

                    candidate.CustomWpkPaths[pkg] = path;
                    match = (candidate, pkg);
                    candidate = null; // ownership transferred
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log.Warning($"Could not check WPK companion {Path.GetFileName(sidecar)}: {e.Message}");
                }
                finally
                {
                    candidate?.Dispose();
                }
            }
            return match;
        }
        catch
        {
            match?.Reader.Dispose();
            throw;
        }
    }

    private static bool MatchesRecord(ArchiveEntryInfo row, FileStream file)
    {
        Span<byte> header = stackalloc byte[24];
        var length = 0;
        while (length < header.Length)
        {
            var read = RandomAccess.Read(file.SafeFileHandle, header[length..], row.Offset + length);
            if (read == 0) return false;
            length += read;
        }
        return header[..4].SequenceEqual(WpkConstants.EmbeddedMagic) &&
               Convert.ToHexStringLower(header[8..]).Equals(row.IndexHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadMagic(Stream stream, ReadOnlySpan<byte> expected)
    {
        Span<byte> bytes = stackalloc byte[4];
        return stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length &&
               bytes.SequenceEqual(expected);
    }

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);
    public ArchiveEntryInfo GetEntryInfo(int index) => _rows[index].Info;
    public bool IsEntryLoaded(int index) => _cache.Find(index) is not null;
    public bool HasEntryData(int index) => _cache.Find(index) is { DataReleased: false };
    public void ReleaseEntryData(int index) => _cache.Release(index);
    public ArchiveEntry? FindEntryById(int index) => _cache.Find(index);

    public ArchiveEntry LoadEntry(int index)
    {
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    public ArchiveEntry DecodeEntry(int index) => Decode(index, scan: false);
    ArchiveEntry IArchiveEntryScanner.ScanEntry(int index) => Decode(index, scan: true);

    private ArchiveEntry Decode(int index, bool scan)
    {
        _lifetime.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var row = _rows[index];
            if (row.Source is not { } source)
                return _cache.Find(index) ?? throw new InvalidDataException("Synthetic WPK entry is unavailable.");
            var entry = scan ? ((IArchiveEntryScanner)_primary).ScanEntry(source) : _primary.DecodeEntry(source);
            if (row.Info.Filename != row.Info.IndexHash) entry.Filename = row.Info.Filename;
            return entry;
        }
        finally
        {
            _lifetime.ExitReadLock();
        }
    }

    public void PublishEntry(int index, ArchiveEntry entry) => _cache.Publish(index, entry);

    public bool RenameEntry(int index, string name)
    {
        var row = _rows[index];
        if (row.Info.Filename == name) return false;
        _rows[index] = row with { Info = row.Info with { Filename = name } };
        if (_cache.Find(index) is { } cache) cache.Filename = name;
        return true;
    }

    public void ReplaceIndex(IReadOnlyList<ArchiveIndexItem> rows)
    {
        var replacement = new List<Row>(rows.Count);
        var payloads = new List<(int Index, ArchiveEntry Entry)>();
        foreach (var row in rows)
        {
            if (row.SourceIndex is { } source)
                replacement.Add(_rows[source]);
            else if (row.Entry is { IsSynthetic: true } synthetic)
                replacement.Add(new Row(null, new ArchiveEntryInfo(synthetic.Filename, synthetic.FileSignature,
                    synthetic.FileOffset, synthetic.FileLength, synthetic.FileOriginalLength, "", "", synthetic.IndexHash)));
            else
                throw new ArgumentException("New WPK rows require synthetic payloads.", nameof(rows));

            var cached = row.Entry ?? (row.SourceIndex is { } previous ? _cache.Find(previous) : null);
            if (cached is not null) payloads.Add((replacement.Count - 1, cached));
        }

        _rows = replacement;
        _visible = IndexVisible(_rows);
        _cache.Clear();
        foreach (var (index, entry) in payloads) _cache.Publish(index, entry);
        IndexVersion++;
    }

    private static Dictionary<int, int> IndexVisible(List<Row> rows)
    {
        var result = new Dictionary<int, int>(rows.Count);
        for (var index = 0; index < rows.Count; index++)
            if (rows[index].Source is { } row) result.TryAdd(row, index);
        return result;
    }

    public int ApplyPathMapping(IReadOnlyList<string>? tablePaths = null, string? pathIndexPath = null)
    {
        lock (_gate)
        {
            _selectedNameTables = tablePaths?.ToArray();
            _lookups.Remove(_primary);
        }
        return Mapping?.RestorePaths(this, tablePaths, pathIndexPath) ?? 0;
    }

    public int FindEntryByPathHash(string relativePath)
    {
        lock (_gate)
        {
            if (_disposed || !HasCompanionIndex) return -1;
            var (bucket, relative) = Packages.Resolve(relativePath);
            var source = Lookup(_primary).Find(relativePath);
            if (source < 0 && relative != relativePath && bucket == Path.GetFileNameWithoutExtension(IndexPath))
                source = Lookup(_primary).Find(relative);
            // Direct IDX also supports legacy THY-only mappings and merged hot updates.
            if (source < 0 && !_package.HasValue)
                source = _primary.FindEntryByPathHash(bucket == Path.GetFileNameWithoutExtension(IndexPath)
                    ? relative : relativePath);
            return _visible.GetValueOrDefault(source, -1);
        }
    }

    public void PrepareAudioEvents(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_eventAudio is not null) return;
            if (!HasCompanionIndex) throw new InvalidOperationException("Wwise mounting requires a companion IDX.");
            var catalog = string.Equals(Path.GetFileNameWithoutExtension(IndexPath), "wwise", StringComparison.OrdinalIgnoreCase)
                ? _primary : _catalogs.GetOrMount("wwise", OpenCatalog);
            if (catalog is null) throw new FileNotFoundException("Wwise companion index (wwise.idx) not found.");
            var resolver = WwiseArchiveEventResolver.Build(catalog, IdentityVWwiseIndex.BundledIndexPath(), cancellationToken);
            if (resolver.BankCount == 0) throw new InvalidDataException("No readable Wwise banks in wwise.idx.");
            _audioCatalog = catalog;
            RegisterAudioMounts();
            _eventAudio = resolver;
        }
    }

    public IReadOnlyList<string> GetAudioEventNames(CancellationToken cancellationToken)
    {
        PrepareAudioEvents(cancellationToken);
        lock (_gate) return _eventAudio?.EventNames ?? [];
    }

    public IReadOnlyDictionary<AnimationAudioKey, string> GetAnimationAudioBindings(string animationPath,
        string? modelPath, IReadOnlyList<AnimationAudioKey> keys, CancellationToken cancellationToken) =>
        IdentityVAnimationAudio.Bind(this, animationPath, modelPath, keys, cancellationToken);

    public AudioEventSwitch? GetAnimationSwitch(string animationPath, string? modelPath, CancellationToken cancellationToken) =>
        IdentityVAnimationAudio.ReadRoleSwitch(this, animationPath, modelPath, cancellationToken);

    public bool CanPreviewAudioEvent(string eventName, CancellationToken cancellationToken, AudioEventSwitch? selection = null)
    {
        PrepareAudioEvents(cancellationToken);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _eventAudio?.CanPreview(IdentityVWwiseIndex.NormalizeEventName(eventName), cancellationToken, selection) == true;
        }
    }

    private void RegisterAudioMounts()
    {
        if (_audioCatalog is null) return;
        foreach (var path in _audioCatalog.PathResolver.OpenedPayloadPaths)
            if (_mounted.Add(path)) Log.Info($"Mounted Wwise dependency: {Path.GetFileName(path)}");
    }

    public ArchiveEntry? ResolveAudioEvent(string eventName, CancellationToken cancellationToken) =>
        ResolveAudioEvent(eventName, cancellationToken, null);

    public ArchiveEntry? ResolveAudioEvent(string eventName, CancellationToken cancellationToken, AudioEventSwitch? selection)
    {
        PrepareAudioEvents(cancellationToken);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return null;
            try { return _eventAudio?.Resolve(IdentityVWwiseIndex.NormalizeEventName(eventName), cancellationToken, selection); }
            finally { RegisterAudioMounts(); }
        }
    }

    public byte[]? ReadDependency(string logicalPath, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !HasCompanionIndex || Path.IsPathRooted(logicalPath) || logicalPath.Contains(':') ||
                logicalPath.Split('/').Any(part => part is ".." or ".")) return null;

            var (bucket, relative) = Packages.Resolve(logicalPath);
            var primaryStem = Path.GetFileNameWithoutExtension(IndexPath);
            // Full paths can also appear in a monolithic res index.
            var hit = ReadIndexed(_primary, logicalPath, cancellationToken);
            if (hit is not null) return hit;
            if (relative != logicalPath && bucket == primaryStem &&
                ReadIndexed(_primary, relative, cancellationToken) is { } sameBucket) return sameBucket;

            if (bucket is null || bucket == primaryStem) return null;
            var sibling = _catalogs.GetOrMount(bucket, OpenCatalog);
            return sibling is null ? null : ReadIndexed(sibling, relative, cancellationToken);
        }
    }

    private byte[]? ReadIndexed(IdxWpkFile catalog, string relative, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var index = Lookup(catalog).Find(relative);
        if (index < 0) return null; // Neither an unmatched bucket nor a loose slot opens a WPK.
        try
        {
            var info = catalog.GetEntryInfo(index);
            if (info.IsLooseFile) return null;
            var package = catalog.GetPackageId(index);
            var path = catalog.PathResolver.FindWpkPath(package);
            var handle = catalog.PathResolver.GetWpkHandle(package);
            if (handle is null || !MatchesRecord(info, handle)) return null;
            if (!string.Equals(path, FilePath, StringComparison.Ordinal) && _mounted.Add(path))
                Log.Info($"Mounted WPK dependency: {Path.GetFileName(path)}");
            var entry = catalog.DecodeEntry(index);
            return entry.GetLoadError() is null && entry.Data.Length > 0 ? entry.Data : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not read packaged dependency {relative}: {e.Message}");
            return null;
        }
    }

    private IdxWpkFile? OpenCatalog(string stem)
    {
        IdxWpkFile? reader = null;
        var path = Path.Combine(Path.GetDirectoryName(IndexPath!)!, stem + ".idx");
        try
        {
            if (File.Exists(path))
            {
                using var probe = SharedFile.OpenRead(path);
                if (ReadMagic(probe, WpkConstants.IdxMagic)) reader = new IdxWpkFile(path, gameId: Game);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warning($"Dependency index unavailable: {stem}.idx ({e.Message})");
        }
        return reader;
    }

    private ExactLookup Lookup(IdxWpkFile catalog)
    {
        if (!_lookups.TryGetValue(catalog, out var lookup))
        {
            var tables = catalog == _primary && _selectedNameTables is not null ? _selectedNameTables :
                catalog.Mapping?.FindNameTables(catalog.IndexPath!, requireItemTable: true) ?? [];
            _lookups.Add(catalog, lookup = new ExactLookup(catalog, tables,
                catalog == _primary ? _package : null));
        }
        return lookup;
    }

    private sealed class ExactLookup
    {
        private readonly Dictionary<(uint Key, uint Item), string?> _keys = [];
        private readonly Dictionary<string, int> _rows = new(StringComparer.Ordinal);

        public ExactLookup(IdxWpkFile catalog, IReadOnlyList<string> tables, uint? primaryPackage)
        {
            foreach (var (entry, index) in catalog.EnumerateEntries().Select((entry, index) => (entry, index)))
            {
                var hash = entry.Info.IndexHash;
                if (string.IsNullOrEmpty(hash)) continue;
                if (!_rows.TryAdd(hash, index) &&
                    primaryPackage.HasValue && catalog.GetPackageId(index) == primaryPackage)
                    _rows[hash] = index;
            }

            foreach (var table in tables)
            {
                try
                {
                    // A second hash is mandatory before mounting a payload package.
                    var pairs = VfsHashTable.ReadRows(table)
                        // Ignore obsolete name mappings whose payload is absent from this catalog.
                        .Where(row => row.Item.HasValue && _rows.ContainsKey(row.Md5))
                        .GroupBy(row => (row.Key, row.Item!.Value));
                    foreach (var group in pairs)
                    {
                        var ids = group.Select(r => r.Md5).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                        var unique = ids.Length == 1 ? ids[0] : null;
                        if (!_keys.TryAdd(group.Key, unique) && _keys[group.Key] != unique)
                            _keys[group.Key] = null;
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log.Warning($"Exact WPK name index skipped: {Path.GetFileName(table)} ({e.Message})");
                }
            }
        }

        public int Find(string relativePath)
        {
            var bytes = Encoding.UTF8.GetBytes(relativePath);
            var item = XxHash32.HashToUInt32(bytes, 16361);
            var old = _keys.GetValueOrDefault((XxHash32.HashToUInt32(bytes, 163), item));
            var newer = _keys.GetValueOrDefault((XxHash32.HashToUInt32(bytes, 123), item));
            if (old is not null && newer is not null && old != newer) return -1;
            return (old ?? newer) is { } md5 ? _rows.GetValueOrDefault(md5, -1) : -1;
        }
    }

    public void Dispose()
    {
        _lifetime.EnterWriteLock();
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                IndexVersion++;
                _cache.Clear();
                _primary.Dispose();
                _catalogs.Dispose();
                _lookups.Clear();
                _eventAudio = null;
                _audioCatalog = null;
                _mounted.Clear();
            }
        }
        finally
        {
            _lifetime.ExitWriteLock();
        }
    }
}

using System.Buffers.Binary;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Core.Wpk;

/// <summary>
/// Reader for SKPW IDX + WPK packages and standalone FKPW WPK files.
/// Ported from core/wpk/wpk_file.py.
/// </summary>
public sealed class IdxWpkFile : IPathMappedArchive, IArchiveEntryScanner
{
    private readonly Dictionary<uint, FileStream?> _wpkCache = [];
    private readonly Dictionary<string, FileStream?> _altHandleCache = [];
    private bool _disposed;
    private IReadOnlyList<string>? _selectedNameTables;
    private Lazy<VfsEntryLookup?> _pathLookup;

    public string FilePath { get; }
    public string ArchiveType => Mode == "idx" ? "SKPW IDX" : "FKPW WPK";
    public bool MergeCounterpart { get; }
    public bool RestorePaths { get; }

    private ArchiveEntryCache _cache = new();
    public long IndexVersion { get; private set; }
    private List<WpkIndexRecord> Indices { get; set; } = [];
    public int FileCount => Indices.Count;

    public ArchiveEntryInfo GetEntryInfo(int index)
    {
        var record = Indices[index];
        return record.GetInfo() with { IsLooseFile = Mode == "idx" && WpkPathResolver.IsSlotFilePkg(record.PkgId) };
    }

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    /// <summary>Package number recorded by the IDX for a row (zero for a standalone WPK).</summary>
    public uint GetPackageId(int index) => Indices[index].PkgId;

    /// <summary>Plugin id of the game this package belongs to, when known.</summary>
    public string? GameId { get; }
    public IGameMappingSupport? Mapping { get; }

    public string Mode { get; private set; } = string.Empty;
    public string? IndexPath { get; private set; }
    public string? WpkPath { get; private set; }
    public string BaseDir { get; }
    public string BaseStem { get; }
    public string? CounterpartIdxPath { get; private set; }
    public long WpkSize { get; private set; }

    private const int LoadFailureLogLimit = 3;

    private int _missingEntryCount;
    private int _partialEntryCount;
    private int _otherErrorCount;
    private readonly Lock _handleGate = new();
    private readonly Lock _loadFailureGate = new();
    private readonly Dictionary<string, int> _loadFailureCounts = [];
    private readonly HashSet<string> _failedAltOpens = [];

    public int MissingEntryCount => Volatile.Read(ref _missingEntryCount);
    public int PartialEntryCount => Volatile.Read(ref _partialEntryCount);
    public int OtherErrorCount => Volatile.Read(ref _otherErrorCount);

    public WpkPathResolver PathResolver { get; }
    public Dictionary<uint, string> CustomWpkPaths { get; } = [];

    private readonly SlotFileResolver _slotFileResolver;
    private readonly WpkPayloadProcessor _payloadProcessor = new();

    public IdxWpkFile(string filePath, bool mergeCounterpart = false, bool restorePaths = false, string? gameId = null)
    {
        FilePath = filePath;
        MergeCounterpart = mergeCounterpart;
        RestorePaths = restorePaths;
        GameId = gameId;
        BaseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? ".";
        BaseStem = Path.GetFileNameWithoutExtension(filePath);
        PathResolver = new WpkPathResolver(this);
        _slotFileResolver = new SlotFileResolver(this);
        _pathLookup = new Lazy<VfsEntryLookup?>(CreatePathLookup);

        Span<byte> magic = stackalloc byte[4];
        using (var probe = SharedFile.OpenRead(filePath))
        {
            probe.ReadExactly(magic);
        }

        if (magic.SequenceEqual(WpkConstants.IdxMagic))
        {
            Mode = "idx";
            Mapping = PathMapping.ForGame(gameId);
            IndexPath = filePath;
            Log.Info($"Opening IDX file: {IndexPath}");
            using var file = SharedFile.OpenRead(IndexPath);
            var count = IdxReader.ReadHeader(file);
            Indices = IdxReader.ReadIdxIndices(file, count);
            if (MergeCounterpart)
            {
                MergeCounterpartIdx();
            }
        }
        else if (magic.SequenceEqual(WpkConstants.WpkMagic))
        {
            Mode = "wpk";
            WpkPath = filePath;
            Log.Info($"Opening standalone WPK file: {WpkPath}");
            try
            {
                var file = PathResolver.GetWpkHandle(0) ?? throw new FileNotFoundException("WPK is missing.", WpkPath);
                WpkSize = WpkStandalone.ReadHeader(file);
                Indices.AddRange(WpkStandalone.ScanIndices(file));
            }
            catch
            {
                PathResolver.Close();
                throw;
            }
            CustomWpkPaths[0] = WpkPath;
        }
        else
        {
            throw new InvalidDataException($"Unsupported IDX/WPK file type: {filePath}");
        }

        if (Mode == "idx" && RestorePaths)
        {
            Mapping?.RestorePaths(this);
        }
    }

    /// <summary>
    /// Re-run path restoration with the given .thy tables (base first) and an
    /// optional path_index.bin (null keeps the bundled one).
    /// </summary>
    public int ApplyPathMapping(IReadOnlyList<string>? tablePaths = null, string? pathIndexPath = null)
    {
        if (Mode != "idx")
        {
            return 0;
        }
        var restored = Mapping?.RestorePaths(this, tablePaths, pathIndexPath) ?? 0;
        _selectedNameTables = tablePaths?.ToArray();
        ResetPathLookup();
        return restored;
    }

    /// <summary>Updates the indexed name and any published entry for the row.</summary>
    public bool RenameEntry(int index, string name)
    {
        var record = Indices[index];
        if (record.Filename == name)
        {
            return false;
        }

        record.Filename = name;
        if (_cache.Find(index) is { } entry)
        {
            entry.Filename = name;
        }
        return true;
    }

    public int FindEntryByPathHash(string relativePath) =>
        Volatile.Read(ref _pathLookup).Value?.Find(relativePath) ?? -1;

    private VfsEntryLookup? CreatePathLookup()
    {
        if (IndexPath is null || Mapping is not { } mapping)
        {
            return null;
        }

        var tables = _selectedNameTables ?? mapping.FindNameTables(IndexPath, requireItemTable: false);
        return VfsEntryLookup.Create(this, mapping, tables);
    }

    private void ResetPathLookup() =>
        Volatile.Write(ref _pathLookup, new Lazy<VfsEntryLookup?>(CreatePathLookup));

    public void ReplaceIndex(IReadOnlyList<ArchiveIndexItem> rows)
    {
        var indices = new List<WpkIndexRecord>(rows.Count);
        var entries = new ArchiveEntryCache();
        foreach (var row in rows)
        {
            var newIndex = indices.Count;
            if (row.SourceIndex is { } sourceIndex)
            {
                indices.Add(Indices[sourceIndex]);
            }
            else if (row.Entry is { IsSynthetic: true } synthetic)
            {
                indices.Add(WpkIndexRecord.FromSyntheticMedia(synthetic));
            }
            else
            {
                throw new ArgumentException("New archive rows require synthetic payloads.", nameof(rows));
            }

            if (row.Entry is { } entry)
            {
                entries.Publish(newIndex, entry);
            }
        }

        Indices = indices;
        _cache = entries;
        IndexVersion++;
        ResetPathLookup();
    }

    private static List<WpkIndexRecord> ReadIdxRecords(string idxPath)
    {
        using var file = SharedFile.OpenRead(idxPath);
        return IdxReader.ReadIdxIndices(file, IdxReader.ReadHeader(file));
    }

    /// <summary>
    /// Overlay this IDX with its counterpart (base &lt;root&gt;/res &lt;-&gt; hot &lt;root&gt;/Documents/res).
    /// Hot rows win on identical md5.
    /// </summary>
    private void MergeCounterpartIdx()
    {
        var idxDir = Path.GetDirectoryName(Path.GetFullPath(IndexPath ?? FilePath))!;
        var name = Path.GetFileName(IndexPath ?? FilePath)!;
        var parent = Path.GetDirectoryName(idxDir)!;
        var isHot = string.Equals(Path.GetFileName(parent), "documents", StringComparison.OrdinalIgnoreCase);
        var counterpartDir = isHot
            ? Path.Combine(Path.GetDirectoryName(parent)!, Path.GetFileName(idxDir))
            : Path.Combine(parent, "Documents", Path.GetFileName(idxDir));
        var counterpart = Path.Combine(counterpartDir, name);
        if (!File.Exists(counterpart))
        {
            return;
        }

        List<WpkIndexRecord> records;
        try
        {
            records = ReadIdxRecords(counterpart);
        }
        catch (Exception exc)
        {
            Log.Error($"Failed to read counterpart IDX {counterpart}: {exc.Message}");
            return;
        }

        var current = Indices.ToDictionary(i => i.IndexHash, StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var replaced = 0;
        foreach (var rec in records)
        {
            if (current.TryGetValue(rec.IndexHash, out var index))
            {
                if (!isHot)
                {
                    // Counterpart is the hot package: its version wins.
                    index.PkgId = rec.PkgId;
                    index.FileOffset = rec.FileOffset;
                    index.FileLength = rec.FileLength;
                    index.FileOriginalLength = rec.FileLength;
                    index.HdrSize = rec.HdrSize;
                    index.PayloadSize = rec.PayloadSize;
                    index.AltDir = counterpartDir;
                    replaced++;
                }
                continue;
            }

            // Counterpart-only entries historically use the first 16 hex digits as a big-endian signature.
            rec.FileSignature = BinaryPrimitives.ReverseEndianness(rec.FileSignature);
            rec.AltDir = counterpartDir;
            Indices.Add(rec);
            current[rec.IndexHash] = rec;
            added++;
        }

        CounterpartIdxPath = counterpart;
        Log.Info($"IDX overlay: merged {counterpart} ({added} added, {replaced} replaced, {Indices.Count} rows total)");
    }

    private FileStream? GetAltWpkHandle(string? altDir, uint pkgId)
    {
        if (altDir is null)
        {
            return PathResolver.GetWpkHandle(pkgId);
        }
        var key = $"{altDir}|{pkgId}";
        bool retrySharingViolations;
        lock (_handleGate)
        {
            if (_altHandleCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            retrySharingViolations = !_failedAltOpens.Contains(key);
        }

        FileStream? handle = null;
        var candidates = new List<string>
        {
            Path.Combine(altDir, $"{BaseStem}{WpkPathResolver.PkgName(pkgId)}.wpk"),
            Path.Combine(altDir, $"{BaseStem}_{WpkPathResolver.PkgName(pkgId)}.wpk"),
        };
        if (Directory.Exists(altDir))
        {
            foreach (var entry in Directory.EnumerateFiles(altDir))
            {
                if (WpkPathResolver.ParseWpkSuffix(Path.GetFileName(entry), BaseStem) == pkgId)
                {
                    candidates.Add(entry);
                }
            }
        }
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                try
                {
                    handle = SharedFile.OpenRead(candidate, retrySharingViolations);
                }
                catch (IOException)
                {
                    lock (_handleGate)
                    {
                        _failedAltOpens.Add(key);
                    }

                    throw;
                }
                break;
            }
        }

        lock (_handleGate)
        {
            if (_altHandleCache.TryGetValue(key, out var existing))
            {
                handle?.Dispose();
                return existing;
            }
            _failedAltOpens.Remove(key);
            _altHandleCache[key] = handle;
            return handle;
        }
    }

    public bool IsEntryLoaded(int index) => _cache.Find(index) is not null;

    public bool HasEntryData(int index) => _cache.Find(index) is { DataReleased: false };

    public void ReleaseEntryData(int index) => _cache.Release(index);

    public ArchiveEntry? FindEntryByName(string path) => _cache.FindByName(path);

    public ArchiveEntry? FindEntryById(int index)
    {
        if (index < 0 || index >= Indices.Count)
        {
            var failed = new ArchiveEntry();
            Log.Critical($"Entry index out of range: {index}");
            failed.DataFlags |= ArchiveEntryDataFlags.Error;
            return failed;
        }
        return _cache.Find(index);
    }

    public bool CanDecodeConcurrently => true;

    /// <summary>Load an entry into the cache (load_entry).</summary>
    public ArchiveEntry LoadEntry(int index)
    {
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    /// <summary>Publishes a decoded entry into the entry cache.</summary>
    public void PublishEntry(int index, ArchiveEntry entry) => _cache.Publish(index, entry);

    /// <summary>
    /// Decodes an entry without caching it. Safe to call from several threads:
    /// package handles are only opened under the resolver locks and all payload
    /// reads are positional.
    /// </summary>
    public ArchiveEntry DecodeEntry(int index) => DecodeEntry(index, scan: false);

    ArchiveEntry IArchiveEntryScanner.ScanEntry(int index) => DecodeEntry(index, scan: true);

    private ArchiveEntry DecodeEntry(int index, bool scan)
    {
        if (_cache.Find(index) is { IsSynthetic: true } cached)
        {
            return cached;
        }

        var record = Indices[index];
        var entry = new ArchiveEntry(record);
        try
        {
            LoadEntryData(entry, record, scan);
        }
        catch (FileNotFoundException)
        {
            MarkLoadError(entry, "resource is missing or located in a different resource pack",
                "deleted_or_in_other_pack");
            Interlocked.Increment(ref _missingEntryCount);
            return entry;
        }
        catch (EndOfStreamException)
        {
            MarkLoadError(entry, "resource data is incomplete, possibly due to a corrupted pack or mismatched index",
                "partial_or_mismatched");
            Interlocked.Increment(ref _partialEntryCount);
            return entry;
        }
        catch (Exception exc)
        {
            LogLoadFailure(index, exc.Message);
            MarkLoadError(entry, exc.Message, "other");
            Interlocked.Increment(ref _otherErrorCount);
            return entry;
        }

        if (!entry.Filename.Contains('.'))
        {
            entry.Filename = $"{entry.Filename}.{entry.Extension}";
        }
        entry.State = ArchiveEntryState.Cached;
        return entry;
    }

    // One unavailable package fails every row that points at it, so repeated errors
    // drop to debug and the counters report the total.
    private void LogLoadFailure(int index, string message)
    {
        int count;
        lock (_loadFailureGate)
        {
            _loadFailureCounts.TryGetValue(message, out count);
            count++;
            _loadFailureCounts[message] = count;
        }

        if (count <= LoadFailureLogLimit)
        {
            Log.Error($"Failed to load IDX/WPK entry {index}: {message}");
        }
        else
        {
            Log.Debug($"Failed to load IDX/WPK entry {index} ({count} rows with this error so far): {message}");
        }
    }

    private static void MarkLoadError(ArchiveEntry entry, string message, string reason)
    {
        entry.ReleaseData();
        entry.Extension = "bin";
        entry.Category = Detection.GetFileCategory(entry.Extension);
        entry.DataFlags |= ArchiveEntryDataFlags.Error;
        entry.FormatMetadata["load_error"] = message;
        entry.FormatMetadata["missing_reason"] = reason;
        entry.State = ArchiveEntryState.Cached;
    }

    private void LoadEntryData(ArchiveEntry entry, WpkIndexRecord record, bool scan)
    {
        var pkgId = record.PkgId;
        var slot = Mode == "idx" && WpkPathResolver.IsSlotFilePkg(pkgId);
        var stage1Context = $"{entry.Filename} pkg={pkgId} source={(slot ? "slot_file" : Mode)}";
        var decoded = false;

        if (slot)
        {
            var rawData = _slotFileResolver.ReadSlotFileData(record);
            if (rawData is null)
            {
                throw new FileNotFoundException(
                    $"Missing slot_file for pkg_id={pkgId} in {PathResolver.GetSlotFileDir()}");
            }
            entry.IsLooseFile = true;
            entry.FileLength = (uint)rawData.Length;
            entry.FileOriginalLength = (uint)rawData.Length;
            var payloadSize = (long)record.PayloadSize;
            if (payloadSize <= 0)
            {
                payloadSize = rawData.Length;
            }
            var window = WpkPayloadWindow.Resolve(
                (absOff, length) => Slice(rawData, (int)absOff, length),
                0, payloadSize, record.HdrSize);
            var result = _payloadProcessor.DecodeSlotPayloadAuto(window.Payload, stage1Context);
            decoded = result.Decoded;
            entry.Data = decoded ? result.Data : window.Payload;
        }
        else
        {
            var handle = GetAltWpkHandle(record.AltDir, pkgId);
            if (handle is null)
            {
                throw new FileNotFoundException($"Missing WPK for pkg_id={pkgId} in {record.AltDir ?? BaseDir}");
            }

            var hdrSize = (long)record.HdrSize;
            var payloadSize = (long)record.PayloadSize;
            if (payloadSize <= 0 && entry.FileLength > 0)
            {
                payloadSize = Math.Max(0, entry.FileLength - hdrSize);
            }
            WpkPayloadWindow.Read(handle, entry.FileOffset, payloadSize, hdrSize, entry.Filename, payload =>
            {
                if (payload.IsEmpty)
                {
                    throw new EndOfStreamException($"Failed to read entry data: expected {payloadSize} bytes, got 0");
                }
                if (payload.Length < payloadSize)
                {
                    Log.Warning($"Short payload for {entry.Filename} pkg={pkgId}: expected {payloadSize}, got {payload.Length}");
                }
                var result = WpkDecryption.TryDecodeBody(payload, stage1Context);
                decoded = result.HasValue;
                entry.Data = result?.Body ?? payload.ToArray();
            });
        }

        if (scan && !entry.IsLooseFile && FormatRegistry.HasOnlyBuiltInProcessor)
        {
            _payloadProcessor.UnwrapForScan(entry, stage1Context);
            if (entry.DataReleased)
            {
                return;
            }
        }
        else
        {
            _payloadProcessor.UnwrapNestedPayloads(entry, stage1Context);
        }

        entry.FileLength = (uint)entry.Data.Length;
        entry.FileOriginalLength = (uint)entry.Data.Length;

        PayloadPipeline.ProcessFormat(entry);

        if (Log.IsDebugEnabled)
        {
            Log.Debug($"Loaded IDX/WPK entry: {entry.Filename} pkg={pkgId} off=0x{entry.FileOffset:X} " +
                      $"len={entry.Data.Length} ext={entry.Extension} mode={Mode} stage1={decoded} " +
                      $"unwrap={(entry.UnwrapLayers.Count > 0 ? string.Join(",", entry.UnwrapLayers) : "-")}");
        }
    }

    private static byte[] Slice(byte[] data, int offset, int length)
    {
        if (offset < 0 || offset >= data.Length || length <= 0)
        {
            return [];
        }
        var available = Math.Min(length, data.Length - offset);
        return data[offset..(offset + available)];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        IndexVersion++;
        _cache.Clear();
        PathResolver.Close();
        lock (_handleGate)
        {
            foreach (var handle in _altHandleCache.Values)
            {
                handle?.Dispose();
            }
            _altHandleCache.Clear();
            _failedAltOpens.Clear();
        }
        _wpkCache.Clear();
    }
}

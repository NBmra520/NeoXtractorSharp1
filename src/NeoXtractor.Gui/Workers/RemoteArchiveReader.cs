using System.Collections.Concurrent;
using System.Text.Json;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Gui.Workers;

internal class RemoteArchiveReader : IIndexedArchiveReader
{
    private readonly WorkerConnection _connection;
    private ArchiveHeader _header;
    private JsonElement _open;
    private readonly List<ReplayRequest> _replay = [];
    private bool _needsScanReplay;
    private ScanRow[] _rows = [];
    private readonly ConcurrentDictionary<int, ArchiveEntry> _cache = new();
    private readonly ConcurrentDictionary<string, string> _labels = new(StringComparer.OrdinalIgnoreCase);

    protected RemoteArchiveReader(WorkerConnection connection, ArchiveHeader header)
    {
        _connection = connection;
        _header = header;
    }

    public static async Task<RemoteArchiveReader> OpenAsync(string path, GameConfig? config, CancellationToken token)
    {
        var connection = await WorkerConnection.StartAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var open = WorkerWire.Value(new OpenRequest(path, config, config?.ReadOptions?.EntryPaths));
                var header = connection.Call<ArchiveHeader>("open", open, token);
                RemoteArchiveReader reader = header.Dependencies && header.Mapped
                    ? new RemoteDependencyArchiveReader(connection, header)
                    : header.Mapped ? new RemotePathArchiveReader(connection, header) : new RemoteArchiveReader(connection, header);
                reader._open = open;
                reader._needsScanReplay = !header.Reloadable || !header.Concurrent;
                reader.ReloadIndex(header, token);
                return reader;
            }, token).ConfigureAwait(false);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public int WorkerProcessId => _connection.ProcessId;
    public string FilePath => _header.Path;
    public string? SourceFolder => _header.SourceFolder;
    public string ArchiveType => _header.Type;
    public int FileCount => _header.Count;
    public long IndexVersion => _header.Version;
    public bool CanDecodeConcurrently => _header.Concurrent;
    public bool CanReloadEntries => true;
    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);
    public ArchiveEntryHandle GetEntryHandle(int ordinal) => new(this, ordinal);
    public ArchiveEntryInfo GetEntryInfo(int index) => _rows[index].Info;
    public bool IsEntryLoaded(int index) => _cache.ContainsKey(index);
    public bool HasEntryData(int index) => FindEntryById(index) is { DataReleased: false };
    public ArchiveEntry? FindEntryById(int index) => _cache.GetValueOrDefault(index);
    public void PublishEntry(int index, ArchiveEntry entry) => _cache[index] = entry;
    public void ReleaseEntryData(int index)
    {
        if (_cache.TryGetValue(index, out var entry)) _cache[index] = entry.WithoutPayload();
    }

    public ArchiveEntry DecodeEntry(int index) => Decode(index, default);

    public ArchiveEntry Decode(int index, CancellationToken token)
    {
        var (description, data, source) = _connection.Exchange<EntryDescription>("decode", index, token);
        return description.Materialize(data, source, retainSynthetic: false);
    }

    public ArchiveEntry LoadEntry(int index)
    {
        if (FindEntryById(index) is { DataReleased: false } existing) return existing;
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    public int FindEntryByPathHash(string relativePath) => Call<int>("find-path", relativePath);
    public void Dispose() => _connection.Dispose();

    public bool RequiresOrderedScan => !_header.Concurrent || !_header.Reloadable;
    public bool HasBipedHead(int index) => _rows[index].BipedHead;
    public string? LabelForMd5(string hash) => _labels.GetValueOrDefault(hash);

    public void Scan(int[] indices, CancellationToken token)
    {
        foreach (var row in Call<ScanRow[]>("scan", new ScanRequest(indices), token))
        {
            _rows[row.Index] = row with { Entry = null, Label = null };
            Apply(row);
        }
        Remember("scan", new ScanRequest(indices, ReturnMetadata: false));
    }

    public ExportRecipe CreateExportRecipe(ExportRequest request)
    {
        var needsScan = _needsScanReplay || _replay.Any(step => step.Operation == "wwise");
        var replay = _replay.Where(step => needsScan || step.Operation != "scan").ToArray();
        return new ExportRecipe(_open, replay, request);
    }

    public static async Task<ArchiveExportResult> ExportAsync(ExportRecipe recipe, CancellationToken token,
        IProgress<ArchiveExportUpdate> progress, IProgress<int> process)
    {
        using var worker = await WorkerConnection.StartAsync(token).ConfigureAwait(false);
        process.Report(worker.ProcessId);
        return await Task.Run(() =>
        {
            worker.Call<ArchiveHeader>("open", recipe.Open, token);
            foreach (var step in recipe.Replay)
            {
                token.ThrowIfCancellationRequested();
                worker.Call<JsonElement>(step.Operation, step.Arguments, token);
            }
            return worker.Call<ArchiveExportResult>("export", recipe.Request, token,
                value => progress.Report(WorkerWire.Get<ArchiveExportUpdate>(value)));
        }, token).ConfigureAwait(false);
    }

    internal void Remember(string operation, object arguments)
        => _replay.Add(new ReplayRequest(operation, WorkerWire.Value(arguments)));

    public IWwiseMapping? InitializeWwise(string path, bool dedupe, CancellationToken token)
    {
        var request = new WwiseRequest(path, dedupe);
        var found = Call<bool>("wwise-initial", request, token);
        Remember("wwise-initial", request);
        _needsScanReplay = true;
        RefreshIndex(token);
        return found ? new RemoteWwiseMapping(this) : null;
    }

    protected ArchiveHeader Header => _header;

    internal T Call<T>(string operation, object? args = null, CancellationToken token = default)
        => _connection.Call<T>(operation, args, token);

    protected byte[]? ReadBytes(string operation, object arguments, CancellationToken token)
        => _connection.Exchange<bool>(operation, arguments, token).Data;

    internal void RefreshIndex(CancellationToken token = default) => ReloadIndex(Call<ArchiveHeader>("header", token: token), token);

    private void ReloadIndex(ArchiveHeader header, CancellationToken token)
    {
        var rows = new ScanRow[header.Count];
        var cache = new Dictionary<int, ArchiveEntry>();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        const int batch = 2048;
        for (var offset = 0; offset < rows.Length; offset += batch)
        {
            var page = Call<ScanRow[]>("index", new IndexPage(offset, Math.Min(batch, rows.Length - offset)), token);
            foreach (var row in page)
            {
                rows[row.Index] = row with { Entry = null, Label = null };
                if (row.Entry is { } entry) cache.Add(row.Index, entry.Materialize(retainSynthetic: false));
                if (row.Label is { Length: > 0 } label) labels[row.Info.IndexHash] = label;
            }
        }
        _cache.Clear();
        foreach (var pair in cache) _cache.TryAdd(pair.Key, pair.Value);
        _labels.Clear();
        foreach (var pair in labels) _labels.TryAdd(pair.Key, pair.Value);
        _rows = rows;
        _header = header;
    }

    private void Apply(ScanRow row)
    {
        if (row.Entry is { } entry) _cache[row.Index] = entry.Materialize(retainSynthetic: false);
        else _cache.TryRemove(row.Index, out _);
        if (row.Label is { Length: > 0 } label) _labels[row.Info.IndexHash] = label;
    }
}

internal class RemotePathArchiveReader(WorkerConnection connection, ArchiveHeader header)
    : RemoteArchiveReader(connection, header), IPathMappedArchive
{
    public string? IndexPath => Header.IndexPath;
    public string? GameId => Header.GameId;
    public int ApplyPathMapping(IReadOnlyList<string>? tablePaths = null, string? pathIndexPath = null)
    {
        var request = new MappingRequest(tablePaths?.ToArray(), pathIndexPath);
        var count = Call<int>("path-map", request);
        Remember("path-map", request);
        RefreshIndex();
        return count;
    }

    public bool RenameEntry(int index, string name)
    {
        var request = new ExportSelection(index, name, name, null);
        var changed = Call<bool>("rename", request);
        Remember("rename", request);
        RefreshIndex();
        return changed;
    }

    public void ReplaceIndex(IReadOnlyList<ArchiveIndexItem> rows) =>
        throw new NotSupportedException("Replace the archive index through a worker mapping operation.");
}

internal sealed class RemoteDependencyArchiveReader(WorkerConnection connection, ArchiveHeader header)
    : RemotePathArchiveReader(connection, header), IArchiveDependencySource
{
    public byte[]? ReadDependency(string logicalPath, CancellationToken cancellationToken) =>
        ReadBytes("dependency", logicalPath, cancellationToken);
    public IReadOnlyList<string> MountedDependencyPackages => Call<string[]>("mounted");
}

internal sealed class RemoteWwiseMapping(RemoteArchiveReader reader) : IWwiseMapping
{
    private T Call<T>(string action, string? path = null, string[]? paths = null, string? output = null, bool dedupe = true)
    {
        var request = new WwiseAction(action, path, paths, output, dedupe);
        var result = reader.Call<T>("wwise", request);
        if (action is "load-index" or "load-bundled" or "load-thy-files" or "load-thy" or "autodetect" or
            "mount" or "expand" or "labels" or "invalidate")
            reader.Remember("wwise", request);
        return result;
    }

    public string? BundledIndexPath() => Call<string?>("bundled-path");
    public string IndexFileName => Call<string>("index-name");
    public int LoadIndex(string path) => Call<int>("load-index", path);
    public int LoadBundledIndex() => Call<int>("load-bundled");
    public int LoadThyFiles(IReadOnlyList<string> thyPaths) => Call<int>("load-thy-files", paths: thyPaths.ToArray());
    public int LoadThy(string path) => Call<int>("load-thy", path);
    public void AutodetectThy(string? idxPath) => Call<bool>("autodetect", idxPath);
    public IReadOnlyList<string>? ThyPair(string thyPath) => Call<string[]?>("thy-pair", thyPath);
    public string? ThyPath => Call<string?>("thy-path");
    public int NameCount => Call<int>("name-count");
    public int ShortIdEventCount => Call<int>("short-count");
    public int Md5EventCount => Call<int>("md5-count");
    public int ThyKeyCount => Call<int>("thy-count");
    public string? LabelForMd5(string md5Hex) => reader.LabelForMd5(md5Hex);
    public int MountArchiveBanks(IArchiveReader archive) => Call<int>("mount");
    public int ExpandBanks(IArchiveIndexEditor archive, bool dedupe)
    {
        var count = Call<int>("expand", dedupe: dedupe);
        reader.RefreshIndex();
        return count;
    }
    public void ApplyBankLabels(IArchiveIndexEditor archive)
    {
        Call<bool>("labels");
        reader.RefreshIndex();
    }
    public int BuildAndSaveIndex(string eventsPath, string outPath) => Call<int>("build", eventsPath, output: outPath);
    public void InvalidateHashIndex() => Call<bool>("invalidate");
}

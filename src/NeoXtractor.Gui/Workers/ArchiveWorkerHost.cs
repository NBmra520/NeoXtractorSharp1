using System.IO.Pipes;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Gui.Archives;

namespace NeoXtractor.Gui.Workers;

internal sealed class ArchiveWorkerHost(NamedPipeClientStream pipe) : IDisposable
{
    private IArchiveReader? _reader;
    private IWwiseMapping? _wwise;
    private readonly HashSet<ArchiveEntry> _bipedHead = new(ReferenceEqualityComparer.Instance);

    private IArchiveReader Reader => _reader ?? throw new InvalidOperationException("No archive is open.");

    public static void Run(string name)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(30000);
        using var host = new ArchiveWorkerHost(pipe);
        host.Listen();
    }

    private void Listen()
    {
        Task pending = Task.CompletedTask;
        CancellationTokenSource? cancellation = null;
        Guid active = default;
        try
        {
            while (true)
            {
                var request = WorkerWire.Read<WorkerRequest>(pipe);
                if (request.Operation == "cancel")
                {
                    if (request.Id == active) cancellation?.Cancel();
                    continue;
                }
                pending.GetAwaiter().GetResult();
                cancellation?.Dispose();
                var next = new CancellationTokenSource();
                cancellation = next;
                active = request.Id;
                pending = Task.Run(() => Execute(request, next.Token));
            }
        }
        catch (IOException) { }
        finally
        {
            cancellation?.Cancel();
            try { pending.GetAwaiter().GetResult(); }
            catch (IOException) { }
            cancellation?.Dispose();
        }
    }

    private void Execute(WorkerRequest request, CancellationToken token)
    {
        void Reply<T>(T value, byte[]? data = null, byte[]? source = null, bool progress = false)
        {
            WorkerWire.Write(pipe, new WorkerReply(request.Id, WorkerWire.Value(value), Progress: progress));
            WorkerWire.WriteBytes(pipe, data);
            WorkerWire.WriteBytes(pipe, source);
            pipe.Flush();
        }
        T Args<T>() => WorkerWire.Get<T>(request.Arguments);

        try
        {
            switch (request.Operation)
            {
                case "open":
                    var open = Args<OpenRequest>();
                    var config = open.Config;
                    if (config?.ReadOptions is { } read)
                        config.ReadOptions = read with { EntryPaths = open.EntryPaths };
                    _reader = ArchiveFactory.Open(open.Path, config?.CreateNpkReadOptions(), new WpkOpenOptions
                    {
                        RestorePaths = true, MergeCounterpart = config?.WwiseEventMap == true, GameId = config?.GameId
                    });
                    Reply(Header());
                    break;
                case "header":
                    Reply(Header());
                    break;
                case "index":
                    var page = Args<IndexPage>();
                    Reply(Enumerable.Range(page.Start, page.Count).Select(Snapshot).ToArray());
                    break;
                case "scan":
                    var scan = Args<ScanRequest>();
                    _bipedHead.UnionWith(ArchiveScan.LoadEntries(Reader, scan.Indices, token));
                    if (scan.ReturnMetadata) Reply(scan.Indices.Select(Snapshot).ToArray());
                    else Reply(true);
                    break;
                case "decode":
                    var handle = Reader.GetEntryHandle(Args<int>());
                    var entry = handle.FindCached() is { DataReleased: false } cached ? cached : handle.Decode();
                    Reply(EntryDescription.FromEntry(entry), entry.Data, entry.SourceData);
                    break;
                case "find-path":
                    Reply(Reader.FindEntryByPathHash(Args<string>()));
                    break;
                case "dependency":
                    Reply(true, (Reader as IArchiveDependencySource)?.ReadDependency(Args<string>(), token));
                    break;
                case "mounted":
                    Reply((Reader as IArchiveDependencySource)?.MountedDependencyPackages ?? []);
                    break;
                case "path-map":
                    var map = Args<MappingRequest>();
                    Reply(((IPathMappedArchive)Reader).ApplyPathMapping(map.Tables, map.IndexPath));
                    break;
                case "rename":
                    var rename = Args<ExportSelection>();
                    Reply(((IArchiveIndexEditor)Reader).RenameEntry(rename.Index, rename.Filename!));
                    break;
                case "wwise-initial":
                    var wwise = Args<WwiseRequest>();
                    _wwise = ArchiveScan.LoadWwiseMapping((IPathMappedArchive)Reader, wwise.Path, wwise.Dedupe, token);
                    if (Reader.CanReloadEntries)
                    {
                        foreach (var item in Reader.EnumerateEntries())
                        {
                            token.ThrowIfCancellationRequested();
                            if (item.FindCached() is { DataReleased: false, IsSynthetic: false }) item.ReleaseData();
                        }
                    }
                    Reply(_wwise is not null);
                    break;
                case "wwise":
                    Reply(ApplyWwise(Args<WwiseAction>()));
                    break;
                case "export":
                    var export = Args<ExportRequest>();
                    if (Reader is IIndexedArchiveReader indexed && indexed.IndexVersion != export.Version)
                        throw new InvalidOperationException("The archive index changed after this task was queued.");
                    var items = export.Items.Select(item =>
                    {
                        var sourceHandle = Reader.GetEntryHandle(item.Index);
                        if (item.Expected is { } expected && sourceHandle.Info != expected)
                            throw new InvalidOperationException($"Entry {item.Index} changed after this task was queued.");
                        var previous = sourceHandle.FindCached();
                        if (previous is null && item.Filename is { } savedName)
                        {
                            previous = new ArchiveEntry { Filename = savedName };
                            previous.ReleaseData();
                        }
                        if (previous is not null && item.Filename is { } name && previous.Filename != name)
                        {
                            previous = EntryDescription.FromEntry(previous).Materialize(
                                previous.DataReleased ? null : previous.Data, previous.SourceData);
                            previous.Filename = name;
                        }
                        return new ArchiveExportItem(sourceHandle, item.DisplayName, previous, item.FallbackName);
                    }).ToArray();
                    var result = ArchiveExport.RunAsync(Reader, items, export.Destination, export.Options, token,
                        new ExportReporter(update => Reply(update, progress: true))).GetAwaiter().GetResult();
                    Reply(result);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown worker operation: {request.Operation}");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            WorkerWire.Write(pipe, new WorkerReply(request.Id, WorkerWire.Value<object?>(null), exception.Message));
            WorkerWire.WriteBytes(pipe, null);
            WorkerWire.WriteBytes(pipe, null);
            pipe.Flush();
        }
    }

    private ArchiveHeader Header()
    {
        var mapped = Reader as IPathMappedArchive;
        return new(Reader.FilePath, Reader.SourceFolder, Reader.ArchiveType, Reader.FileCount,
            (Reader as IIndexedArchiveReader)?.IndexVersion ?? 0, Reader.CanDecodeConcurrently,
            Reader.CanReloadEntries, mapped is not null, mapped?.IndexPath, mapped?.GameId,
            Reader is IArchiveDependencySource);
    }

    private ScanRow Snapshot(int index)
    {
        var handle = Reader.GetEntryHandle(index);
        var info = handle.Info;
        var entry = handle.FindCached();
        return new(index, info, entry is null ? null : EntryDescription.FromEntry(entry),
            entry is not null && _bipedHead.Contains(entry), _wwise?.LabelForMd5(info.IndexHash));
    }

    private object? ApplyWwise(WwiseAction action)
    {
        var index = _wwise ??= ((IPathMappedArchive)Reader).Mapping?.CreateWwiseMapping()
            ?? throw new InvalidOperationException("There is no Wwise mapping for this archive.");
        switch (action.Action)
        {
            case "bundled-path": return index.BundledIndexPath();
            case "index-name": return index.IndexFileName;
            case "load-index": return index.LoadIndex(action.Path!);
            case "load-bundled": return index.LoadBundledIndex();
            case "load-thy-files": return index.LoadThyFiles(action.Paths!);
            case "load-thy": return index.LoadThy(action.Path!);
            case "autodetect": index.AutodetectThy(action.Path); return true;
            case "thy-pair": return index.ThyPair(action.Path!);
            case "thy-path": return index.ThyPath;
            case "name-count": return index.NameCount;
            case "short-count": return index.ShortIdEventCount;
            case "md5-count": return index.Md5EventCount;
            case "thy-count": return index.ThyKeyCount;
            case "mount": return index.MountArchiveBanks(Reader);
            case "expand": return index.ExpandBanks((IArchiveIndexEditor)Reader, action.Dedupe);
            case "labels": index.ApplyBankLabels((IArchiveIndexEditor)Reader); return true;
            case "build": return index.BuildAndSaveIndex(action.Path!, action.Output!);
            case "invalidate": index.InvalidateHashIndex(); return true;
            default: throw new InvalidOperationException("Unknown Wwise mapping operation.");
        }
    }

    public void Dispose() => _reader?.Dispose();

    private sealed class ExportReporter(Action<ArchiveExportUpdate> report) : IProgress<ArchiveExportUpdate>
    {
        private long _tick;
        public void Report(ArchiveExportUpdate value)
        {
            var now = Environment.TickCount64;
            if (now - _tick < 100) return;
            _tick = now;
            report(value);
        }
    }
}

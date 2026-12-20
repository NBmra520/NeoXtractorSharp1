using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Settings;
using NeoXtractor.Gui.Workers;
using Avalonia.Threading;

namespace NeoXtractor.Gui.Archives;

internal enum ExportMode { Extract, Raw, Audio, NbsVideo, NbsAudio }

internal sealed record ArchiveExportPlan(string Title, ArchiveExportOptions Options, ExportSelection[] Items)
{
    public static ArchiveExportPlan Create(IEnumerable<EntryRow> rows, ExportMode mode, SettingsManager settings)
    {
        var selected = mode switch
        {
            ExportMode.Audio => rows.Where(IsAudioRow),
            ExportMode.NbsVideo or ExportMode.NbsAudio => rows.Where(IsNbsRow),
            _ => rows
        };
        var title = mode switch
        {
            ExportMode.Audio => "Converting audio…",
            ExportMode.NbsVideo or ExportMode.NbsAudio => "Exporting video…",
            ExportMode.Raw => "Extracting raw files…",
            _ => "Extracting files…"
        };
        var options = new ArchiveExportOptions
        {
            Decoded = mode != ExportMode.Raw,
            AudioTarget = mode == ExportMode.Audio ? "decoded" : settings.GetString("audio.wwise_export", "origin"),
            VideoTarget = settings.GetString("video.nbs_export", "mkv"),
            TexturesToPng = settings.Get("export.textures_to_png", false),
            Jobs = settings.Get("export.jobs", 0),
            NbsOnlyTarget = mode switch
            {
                ExportMode.NbsVideo => "mkv",
                ExportMode.NbsAudio => "mp3",
                _ => null
            }
        };
        var items = selected.Select(row => new ExportSelection(row.Row, row.DisplayName, row.Entry?.Filename,
            $"unknown_file_{row.Row}", row.Handle.Info)).ToArray();
        return new ArchiveExportPlan(title, options, items);
    }

    public static bool IsAudioRow(EntryRow row)
    {
        return IsAudioExtension(row.Entry?.Extension ?? Path.GetExtension(row.DisplayName).TrimStart('.')) ||
            (row.Entry is null && IsAudioExtension(Path.GetExtension(row.IndexedName).TrimStart('.')));
    }

    private static bool IsAudioExtension(string extension) =>
        extension.Equals("wem", StringComparison.OrdinalIgnoreCase) || AudioBank.IsBankExtension(extension);

    public static bool IsNbsRow(EntryRow row) =>
        string.Equals(row.Entry?.Extension, "nbs", StringComparison.OrdinalIgnoreCase) ||
        row.DisplayName.EndsWith(".nbs", StringComparison.OrdinalIgnoreCase) ||
        row.IndexedName.EndsWith(".nbs", StringComparison.OrdinalIgnoreCase);
}

internal sealed class ArchiveExportController
{
    private ExportTaskItem[] _tasks = [];
    private Task<WorkerConnection>? _worker;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly SemaphoreSlim _requests = new(1, 1);
    private bool _polling;
    private bool _stopping;
    private int _submitting;

    public ArchiveExportController()
    {
        _timer.Tick += async (_, _) => await PollAsync();
    }

    public IReadOnlyList<ExportTaskItem> Tasks => _tasks;
    public int? QueueWorkerProcessId => _worker is { IsCompletedSuccessfully: true } worker ? worker.Result.ProcessId : null;
    public event Action? Changed;
    public bool HasActiveTasks => _submitting > 0 || _tasks.Any(task => task.IsActive);

    public async Task EnqueueAsync(ArchiveSession session, ArchiveExportPlan plan, string destination)
    {
        if (_stopping) throw new InvalidOperationException("The task manager is closing.");
        var reader = (RemoteArchiveReader)session.Reader;
        var request = new ExportRequest(reader.IndexVersion, destination,
            plan.Options with { GameId = session.GameId }, plan.Items);
        var job = new QueueJobRequest(Guid.NewGuid(), reader.FilePath, plan.Title, reader.CreateExportRecipe(request));
        _submitting++;
        Changed?.Invoke();
        await _requests.WaitAsync();
        try
        {
            if (_stopping) throw new InvalidOperationException("The task manager is closing.");
            var worker = await GetWorkerAsync();
            var tasks = await Task.Run(() => worker.Call<ExportTaskItem[]>("enqueue", job));
            Apply(tasks);
            _timer.Start();
        }
        finally
        {
            _requests.Release();
            _submitting--;
            Changed?.Invoke();
        }
    }

    public async Task CancelAsync(ExportTaskItem task)
    {
        if (_worker is null || !task.IsActive || _stopping) return;
        await _requests.WaitAsync();
        try
        {
            if (_worker is not { } pending || _stopping) return;
            var worker = await pending;
            Apply(await Task.Run(() => worker.Call<ExportTaskItem[]>("cancel-task", task.Id)));
        }
        catch (Exception exception)
        {
            Log.Error($"Could not cancel export task: {exception.Message}");
        }
        finally { _requests.Release(); }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        _timer.Stop();
        await _requests.WaitAsync();
        try
        {
            if (_worker is not { } pending) return;
            _worker = null;
            var worker = await pending;
            await Task.Run(() =>
            {
                using (worker) worker.Call<bool>("stop");
            });
        }
        catch (Exception exception)
        {
            Log.Error($"Could not stop the export queue: {exception.Message}");
        }
        finally { _requests.Release(); }
    }

    private async Task<WorkerConnection> GetWorkerAsync()
    {
        var pending = _worker ??= WorkerConnection.StartAsync(default, "--export-queue-worker");
        try
        {
            return await pending;
        }
        catch
        {
            if (ReferenceEquals(_worker, pending)) _worker = null;
            throw;
        }
    }

    private async Task PollAsync()
    {
        if (_polling || _stopping || _worker is not { } pending) return;
        _polling = true;
        await _requests.WaitAsync();
        try
        {
            if (_stopping || !ReferenceEquals(_worker, pending)) return;
            var worker = await pending;
            var tasks = await Task.Run(() => worker.Call<ExportTaskItem[]>("tasks"));
            if (!_stopping)
            {
                Apply(tasks);
                if (!HasActiveTasks) _timer.Stop();
            }
        }
        catch (Exception exception)
        {
            if (!_stopping)
            {
                _timer.Stop();
                _tasks = _tasks.Select(task => task.IsActive
                    ? task with { Status = "Failed", Errors = [exception.Message] } : task).ToArray();
                Changed?.Invoke();
                if (ReferenceEquals(_worker, pending))
                {
                    _worker = null;
                    if (pending.IsCompletedSuccessfully) await Task.Run(pending.Result.Dispose);
                }
            }
        }
        finally
        {
            _requests.Release();
            _polling = false;
        }
    }

    private void Apply(ExportTaskItem[] tasks)
    {
        if (_tasks.Length == tasks.Length && _tasks.Zip(tasks).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Status == pair.Second.Status &&
            pair.First.Completed == pair.Second.Completed && pair.First.WorkerProcessId == pair.Second.WorkerProcessId &&
            pair.First.Failures.SequenceEqual(pair.Second.Failures))) return;
        _tasks = tasks;
        Changed?.Invoke();
    }
}

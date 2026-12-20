using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Settings;
using NeoXtractor.Gui.Workers;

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

internal sealed class ExportTaskItem(string archive, string destination, string title, int total)
{
    public string Archive { get; } = archive;
    public string Destination { get; } = destination;
    public string Title { get; } = title;
    public int Total { get; } = total;
    public int Completed { get; set; }
    public int? WorkerProcessId { get; set; }
    public string Status { get; set; } = "Queued";
    public IReadOnlyList<string> Failures { get; set; } = [];
    public bool IsActive => Status is "Queued" or "Running" or "Cancelling";
    public string Summary => $"{Path.GetFileName(Archive)} · {Title} · {Completed:N0}/{Total:N0} · {Status}";
    internal CancellationTokenSource Cancellation { get; } = new();
}

internal sealed class ArchiveExportController
{
    private readonly Queue<(ExportTaskItem Task, ExportRecipe Recipe)> _queue = new();
    private readonly List<ExportTaskItem> _tasks = [];
    private Task _pump = Task.CompletedTask;
    private bool _pumping;
    private bool _stopping;

    public IReadOnlyList<ExportTaskItem> Tasks => _tasks;
    public event Action? Changed;
    public bool HasActiveTasks => _tasks.Any(task => task.IsActive);

    public void Enqueue(ArchiveSession session, ArchiveExportPlan plan, string destination)
    {
        if (_stopping) throw new InvalidOperationException("The task manager is closing.");
        var reader = (RemoteArchiveReader)session.Reader;
        var task = new ExportTaskItem(reader.FilePath, destination, plan.Title, plan.Items.Length);
        var request = new ExportRequest(reader.IndexVersion, destination, plan.Options with { GameId = session.GameId }, plan.Items);
        _queue.Enqueue((task, reader.CreateExportRecipe(request)));
        _tasks.Add(task);
        Changed?.Invoke();
        if (!_pumping)
        {
            _pumping = true;
            _pump = PumpAsync();
        }
    }

    public void Cancel(ExportTaskItem task)
    {
        if (task.IsActive)
        {
            task.Status = task.Status == "Queued" ? "Cancelled" : "Cancelling";
            task.Cancellation.Cancel();
            Changed?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        foreach (var task in _tasks.Where(task => task.IsActive)) Cancel(task);
        await _pump;
    }

    private async Task PumpAsync()
    {
        try
        {
            while (_queue.TryDequeue(out var work))
            {
                var (task, recipe) = work;
                using (task.Cancellation)
                {
                    try
                    {
                        task.Cancellation.Token.ThrowIfCancellationRequested();
                        task.Status = "Running";
                        Changed?.Invoke();
                        var progress = new Progress<ArchiveExportUpdate>(update =>
                        {
                            if (task.IsActive)
                            {
                                task.Completed = update.Completed;
                                Changed?.Invoke();
                            }
                        });
                        var process = new Progress<int>(pid =>
                        {
                            task.WorkerProcessId = pid;
                            Changed?.Invoke();
                        });
                        var result = await RemoteArchiveReader.ExportAsync(recipe, task.Cancellation.Token, progress, process);
                        task.Completed = task.Total;
                        task.Failures = result.Failures.Select(failure => $"{failure.Filename}: {failure.Message}").ToArray();
                        task.Status = result.Failed > 0 ? "Completed with errors" : "Completed";
                    }
                    catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
                    {
                        task.Status = "Cancelled";
                    }
                    catch (Exception exception)
                    {
                        task.Failures = [exception.Message];
                        task.Status = "Failed";
                        Log.Error($"Export failed: {exception.Message}");
                    }
                    finally
                    {
                        Changed?.Invoke();
                    }
                }
            }
        }
        finally
        {
            _pumping = false;
        }
    }
}

using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Settings;

namespace NeoXtractor.Gui.Archives;

internal enum ExportMode { Extract, Raw, Audio, NbsVideo, NbsAudio }

internal sealed record ArchiveExportPlan(string Title, ArchiveExportOptions Options, ArchiveExportItem[] Items)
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
        var items = selected.Select(row => new ArchiveExportItem(row.Handle, row.DisplayName, row.Entry,
            $"unknown_file_{row.Row}")).ToArray();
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
    private CancellationTokenSource? _cancellation;

    public void Cancel() => _cancellation?.Cancel();

    public async Task<IReadOnlyList<string>> RunAsync(ArchiveSession session, ArchiveExportPlan plan,
        string destination, IProgress<ArchiveExportUpdate> progress)
    {
        if (_cancellation is not null)
        {
            throw new InvalidOperationException("Another export is already running.");
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        try
        {
            var options = plan.Options with { GameId = session.GameId };
            var result = await session.RunOperationAsync((reader, token) =>
                ArchiveExport.RunAsync(reader, plan.Items, destination, options, token, progress), cancellation.Token);
            if (result.FilesRenamed > 0)
            {
                Log.Info($"Wrote {result.FilesWritten} files, renamed {result.FilesRenamed} to avoid conflicts.");
            }
            foreach (var failure in result.Failures)
            {
                Log.Warning($"Export failed for {failure.Filename}: {failure.Message}");
            }
            return result.Failures.Select(failure => $"{failure.Filename}: {failure.Message}").ToArray();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Log.Info($"Archive export cancelled: {destination}");
            return [];
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Error($"Export could not finish: {exception.Message}");
            return [exception.Message];
        }
        finally
        {
            _cancellation = null;
        }
    }
}

using System.Collections.Concurrent;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Video.NewBasis;

namespace NeoXtractor.Gui.Archives;

internal readonly record struct ArchiveExportItem(int Index, ArchiveEntryHandle Handle, string DisplayName, ArchiveEntry? Entry);

internal readonly record struct ArchiveExportOptions(bool Decoded, string AudioTarget, string VideoTarget)
{
    public bool TexturesToPng { get; init; }
    public string? SourceFolder { get; init; }
    public string? GameId { get; init; }
    public string? NbsOnlyTarget { get; init; }
}

internal static class ArchiveExport
{
    public static async Task<IReadOnlyList<string>> RunAsync(
        IReadOnlyList<ArchiveExportItem> items,
        string destination,
        ArchiveExportOptions options,
        bool concurrent, int jobs, IProgress<int> progress,
        CancellationToken cancellationToken)
    {
        var failures = new ConcurrentQueue<string>();
        var batch = new BatchExport(jobs, options.SourceFolder);
        await batch.RunAsync(items.Count, concurrent, i => BatchExport.Estimate(items[i].Handle.Info), async (i, token) =>
        {
            var (index, handle, displayName, previous) = items[i];
            var filename = displayName;
            try
            {
                var previousError = previous?.GetLoadError();
                ArchiveEntry entry;
                if (previous is { DataReleased: false } && previousError is null)
                {
                    entry = previous;
                }
                else
                {
                    entry = handle.Decode();
                    if (previousError is null && previous?.Filename is { Length: > 0 } cachedName)
                    {
                        entry.Filename = cachedName;
                    }
                }
                token.ThrowIfCancellationRequested();

                if (entry.GetLoadError() is { } error)
                {
                    failures.Enqueue($"{filename}: {error}");
                    return;
                }
                if (options.NbsOnlyTarget is not null &&
                    !entry.Extension.Equals("nbs", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                await WriteEntryAsync(destination, index, entry, options, failures, batch, i, concurrent && items.Count == 1, token);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                Log.Warning($"Export failed for {filename}: {exception.Message}");
                failures.Enqueue($"{filename}: {exception.Message}");
            }
        }, cancellationToken, progress);
        return failures.ToArray();
    }

    private static async Task WriteEntryAsync(
        string root, int index, ArchiveEntry entry, ArchiveExportOptions options,
        ConcurrentQueue<string> failures, BatchExport batch, int item, bool parallelTracks, CancellationToken cancellationToken)
    {
        Task WriteFile(string path, byte[] data) => batch.WriteAsync(path, data, item, cancellationToken);

        var filename = entry.GetExportFilename(options.Decoded);
        if (options.Decoded)
        {
            filename = AudioBank.ResolveWemPath(filename, options.GameId);
        }
        var relative = ArchiveExportPath.FromEntryName(filename, $"unknown_file_{index}");
        var output = Path.Combine(root, relative);

        if (options.NbsOnlyTarget is { } kind)
        {
            var video = Nbs.Parse(entry.Data);
            var payload = kind == "mp3" ? video.Audio?.Mp3 : Nbs.ToMkv(video);
            if (payload is not null)
            {
                await WriteFile(Path.ChangeExtension(output, kind), payload);
            }

            return;
        }

        if (options.Decoded)
        {
            var extension = entry.Extension.ToLowerInvariant();
            if (options.AudioTarget != "origin" && extension == "wem")
            {
                var clip = new AudioClip(entry.Data, "wem").ConvertTo(options.AudioTarget);
                await WriteFile(Path.ChangeExtension(output, clip.Extension), clip.Data);
                return;
            }

            if (options.AudioTarget != "origin" && AudioBank.IsBankExtension(extension))
            {
                var bank = AudioBank.Open(entry.Data, options.GameId, entry.Filename);
                var folder = Path.Combine(Path.GetDirectoryName(output) ?? root, Path.GetFileNameWithoutExtension(output));
                await batch.ExportTracksAsync(bank, folder, options.AudioTarget, error =>
                {
                    var failure = $"{entry.Filename}: {error}";
                    Log.Warning($"Export failed for {failure}");
                    failures.Enqueue(failure);
                }, cancellationToken, item, parallelTracks);
                return;
            }

            if (options.VideoTarget != "origin" && extension == "nbs")
            {
                await WriteFile(Path.ChangeExtension(output, options.VideoTarget), ExportFormats.NbsVideo(entry.Data, options.VideoTarget));
                return;
            }
        }

        await batch.WriteEntryAsync(output, entry, options.Decoded, options.TexturesToPng, item, cancellationToken);
    }
}

using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Core.Archives;

/// <summary>Schedules one export and commits duplicate paths in source order.</summary>
public sealed class BatchExport(int jobs, string? sourceFolder = null)
{
    public const int MaxJobs = 32;
    private const long Budget = 256L << 20;
    private readonly int _jobs = jobs <= 0 ? Math.Min(Environment.ProcessorCount, 8) : Math.Min(jobs, MaxJobs);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (int Item, int Track)> _written =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static long Estimate(ArchiveEntryInfo info) =>
        Math.Clamp(info.StoredLength, 0, Budget) + 3 * Math.Clamp(info.OriginalLength, 0, Budget);

    public Task RunAsync(int count, bool concurrent, Func<int, long> estimate,
        Func<int, CancellationToken, ValueTask> export, CancellationToken token, IProgress<int>? progress = null)
        => RunAsync(count, concurrent ? _jobs : 1, estimate, export, token, progress);

    private static async Task RunAsync(int count, int jobs, Func<int, long> estimate,
        Func<int, CancellationToken, ValueTask> export, CancellationToken token, IProgress<int>? progress)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = token };
        var completed = 0;
        var reports = new Lock();
        token.ThrowIfCancellationRequested();
        for (var start = 0; start < count;)
        {
            // Bound each wave by estimated payload bytes. Oversized items run alone.
            var end = start;
            long remaining = Budget;
            do
            {
                token.ThrowIfCancellationRequested();
                var size = Math.Clamp(estimate(end), 4096, Budget);
                if (size > remaining)
                {
                    break;
                }
                remaining -= size;
                end++;
            } while (end < count && remaining > 0);

            if (jobs == 1 || end == start + 1)
            {
                for (var index = start; index < end; index++)
                {
                    token.ThrowIfCancellationRequested();
                    await export(index, token).ConfigureAwait(false);
                    progress?.Report(++completed);
                }
            }
            else
            {
                await Parallel.ForEachAsync(Enumerable.Range(start, end - start), options, async (index, ct) =>
                {
                    await export(index, ct).ConfigureAwait(false);
                    if (progress is not null)
                    {
                        lock (reports)
                        {
                            progress.Report(++completed);
                        }
                    }
                }).ConfigureAwait(false);
            }
            start = end;
        }
        token.ThrowIfCancellationRequested();
    }

    public Task ExportTracksAsync(IAudioBank bank, string folder, string? target, Action<string> onError,
        CancellationToken token, int item = 0, bool concurrent = true)
    {
        // Only Wwise exposes independent in-memory tracks. Avoid nested worker pools.
        return RunAsync(bank.Tracks.Count, concurrent && bank.CanReadConcurrently ? _jobs : 1,
            i => 4L * bank.Tracks[i].StoredBytes, async (i, ct) =>
            {
                var track = bank.Tracks[i];
                try
                {
                    var clip = bank.ReadTrack(i).ConvertTo(target);
                    var relative = ArchiveExportPath.FromEntryName($"{track.FileStem}.{clip.Extension}");
                    await WriteAsync(Path.Combine(folder, relative), clip.Data, item, ct, i);
                }
                catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                {
                    onError($"{track.Name}: {error.Message}");
                }
            }, token, null);
    }

    public async Task WriteEntryAsync(string path, ArchiveEntry entry, bool decoded, bool texturesToPng,
        int item, CancellationToken token)
    {
        var data = entry.GetExportData(decoded);
        if (decoded && texturesToPng && !entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Encrypted) &&
            TextureConverter.Supports(data, entry.Extension))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                data = TextureConverter.Convert(data, entry.Extension).ToPngBytes();
            }
            catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
            {
                await WriteAsync(path, data, item, token).ConfigureAwait(false);
                throw new InvalidDataException($"PNG conversion failed, original saved: {error.Message}", error);
            }
            path = Path.ChangeExtension(path, ".png");
        }
        await WriteAsync(path, data, item, token).ConfigureAwait(false);
    }

    public async Task WriteAsync(string path, byte[] data, int item, CancellationToken token, int track = 0)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        var committed = false;
        try
        {
            await File.WriteAllBytesAsync(temp, data, token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_written.TryGetValue(path, out var last) && last.CompareTo((item, track)) > 0)
                {
                    return;
                }
                if (sourceFolder is not null && !_written.ContainsKey(path) && File.Exists(path))
                {
                    var relative = Path.GetRelativePath(sourceFolder, path);
                    if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        throw new IOException($"Refusing to overwrite a source resource: {relative}");
                    }
                }
                File.Move(temp, path, overwrite: true);
                committed = true;
                _written[path] = (item, track);
            }
        }
        finally
        {
            if (!committed)
            {
                File.Delete(temp);
            }
        }
    }
}

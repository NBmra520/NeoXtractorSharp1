using Microsoft.Win32.SafeHandles;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Core.Archives;

/// <summary>Schedules decoding and writes for one export.</summary>
public sealed class BatchExport(int jobs, string? sourceFolder = null)
{
    public const int MaxJobs = 32;
    private readonly int _jobs = jobs <= 0 ? Math.Min(Environment.ProcessorCount, 8) : Math.Min(jobs, MaxJobs);
    private readonly ExportFileSet _files = new(sourceFolder);
    private volatile string? _lastDirectory;

    public int FilesWritten => _files.Written;
    public int FilesRenamed => _files.Renamed;

    public static long Estimate(ArchiveEntryInfo info) => ArchiveWorkBudget.Estimate(info);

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
            var end = ArchiveWorkBudget.EndExclusive(start, count, estimate, token);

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
                await Parallel.ForAsync(start, end, options, async (index, ct) =>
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
        if (_lastDirectory != folder)
        {
            Directory.CreateDirectory(folder);
            _lastDirectory = folder;
        }

        var temp = Path.Combine(folder, Path.GetRandomFileName());
        // Keep short writes on the current worker. Larger writes remain cancellable.
        var synchronous = data.Length <= 64 * 1024 && Thread.CurrentThread.IsThreadPoolThread;
        var options = synchronous ? FileOptions.None : FileOptions.Asynchronous;
        var handle = OpenTemporaryFile(temp, folder, options);
        var committed = false;
        try
        {
            using (handle)
            {
                token.ThrowIfCancellationRequested();
                if (synchronous)
                {
                    RandomAccess.Write(handle, data, 0);
                }
                else
                {
                    await RandomAccess.WriteAsync(handle, data, 0, token).ConfigureAwait(false);
                }
            }

            _files.Commit(temp, path, item, track, token);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                File.Delete(temp);
            }
        }
    }

    private static SafeFileHandle OpenTemporaryFile(string path, string directory, FileOptions options)
    {
        try
        {
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, options);
        }
        catch (DirectoryNotFoundException)
        {
            Directory.CreateDirectory(directory);
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, options);
        }
    }
}

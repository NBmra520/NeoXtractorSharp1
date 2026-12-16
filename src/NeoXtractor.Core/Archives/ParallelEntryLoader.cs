using System.Collections.Concurrent;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Archives;

/// <summary>Optional scan path for readers that can classify entries without retaining a payload.</summary>
internal interface IArchiveEntryScanner
{
    ArchiveEntry ScanEntry(int index);
}

/// <summary>
/// Decodes archive entries on several threads and publishes them through
/// <see cref="ArchiveEntryHandle.Publish"/>.
/// </summary>
/// <remarks>
/// Decoding runs on worker threads while publishing, the
/// <c>onEntryPublished</c> callback, and payload release all happen on the calling
/// thread, so the entry cache is only written by one thread. Readers that report
/// <see cref="IArchiveReader.CanDecodeConcurrently"/> as <c>false</c> are decoded
/// in the supplied order on the calling thread instead.
/// </remarks>
public static class ParallelEntryLoader
{
    /// <summary>
    /// Decodes the requested entries and publishes the ones that decoded successfully.
    /// </summary>
    /// <param name="reader">Archive whose entries are decoded.</param>
    /// <param name="indices">
    /// Entry indices to decode. Already loaded indices are skipped. Supply them in archive order
    /// when the reader uses a stateful decoder.
    /// </param>
    /// <param name="maxDegreeOfParallelism">
    /// Upper bound of concurrent decodes. Values below 1 are clamped to 1.
    /// </param>
    /// <param name="cancellationToken">Cancels the remaining work.</param>
    /// <param name="retainData">
    /// Keep decoded payloads in the cache. When <c>false</c>, each entry's payload is
    /// released right after <paramref name="onEntryPublished"/> returns, so only the
    /// active workers and the bounded result queue retain scan payloads.
    /// </param>
    /// <param name="onEntryPublished">
    /// Called on the calling thread after an entry was published and before its
    /// payload is released. Use it for progress reporting and release accounting.
    /// </param>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public static void Load(
        IArchiveReader reader,
        IReadOnlyList<int> indices,
        int maxDegreeOfParallelism,
        CancellationToken cancellationToken,
        bool retainData,
        Action<ArchiveEntry>? onEntryPublished = null) =>
        LoadCore(reader, indices, maxDegreeOfParallelism, cancellationToken, retainData, onEntryPublished, null);

    /// <summary>
    /// Publishes list metadata. Texture data may already be released when the callback runs.
    /// Other entries remain available during the callback for content filters.
    /// </summary>
    public static void Scan(IArchiveReader reader, IReadOnlyList<int> indices, int maxDegreeOfParallelism,
        CancellationToken cancellationToken, Action<ArchiveEntry>? onEntryPublished = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var reloadable = reader.CanReloadEntries;
        LoadCore(reader, indices, maxDegreeOfParallelism, cancellationToken, !reloadable, onEntryPublished,
            reloadable ? reader as IArchiveEntryScanner : null);
    }

    private static void LoadCore(IArchiveReader reader, IReadOnlyList<int> indices, int maxDegreeOfParallelism,
        CancellationToken cancellationToken, bool retainData, Action<ArchiveEntry>? onEntryPublished,
        IArchiveEntryScanner? scanner)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(indices);
        cancellationToken.ThrowIfCancellationRequested();

        var pending = new List<ArchiveEntryHandle>(indices.Count);
        foreach (var index in indices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = reader.GetEntryHandle(index);
            if (!handle.IsLoaded)
            {
                pending.Add(handle);
            }
        }

        if (pending.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        var degree = Math.Clamp(maxDegreeOfParallelism, 1, pending.Count);
        if (degree == 1 || !reader.CanDecodeConcurrently)
        {
            foreach (var handle in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Publish(handle, TryDecode(handle, scanner), retainData, onEntryPublished);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        // Format processors are discovered lazily; resolving them here keeps the
        // plugin scan from racing with itself when the first workers start.
        FormatRegistry.GetAllProcessors();

        long Estimate(int i)
        {
            try
            {
                return ArchiveWorkBudget.Estimate(pending[i].Info);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A loose file may disappear after enumeration. Let TryDecode report it in isolation.
                return long.MaxValue;
            }
        }

        for (var start = 0; start < pending.Count;)
        {
            var end = ArchiveWorkBudget.EndExclusive(start, pending.Count, Estimate, cancellationToken);
            if (end == start + 1)
            {
                var handle = pending[start];
                Publish(handle, TryDecode(handle, scanner), retainData, onEntryPublished);
            }
            else
            {
                LoadBatch(pending, start, end, degree, cancellationToken, retainData, onEntryPublished, scanner);
            }
            start = end;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void LoadBatch(List<ArchiveEntryHandle> pending, int start, int end, int degree,
        CancellationToken cancellationToken, bool retainData, Action<ArchiveEntry>? onEntryPublished,
        IArchiveEntryScanner? scanner)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workerToken = stop.Token;
        using var results = new BlockingCollection<(ArchiveEntryHandle Handle, ArchiveEntry? Entry)>(degree * 2);

        var producer = Task.Run(() =>
        {
            try
            {
                Parallel.For(start, end,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = degree,
                        CancellationToken = workerToken,
                    },
                    index =>
                    {
                        var handle = pending[index];
                        results.Add((handle, TryDecode(handle, scanner)), workerToken);
                    });
            }
            catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
            {
            }
            finally
            {
                results.CompleteAdding();
            }
        }, CancellationToken.None);

        try
        {
            foreach (var (handle, entry) in results.GetConsumingEnumerable(cancellationToken))
            {
                Publish(handle, entry, retainData, onEntryPublished);
            }
        }
        catch
        {
            // Publication may fail while workers are blocked on a full queue.
            stop.Cancel();
            try
            {
                producer.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                Log.Error($"Archive decoders also failed while stopping: {exception.Message}");
            }

            throw;
        }

        producer.GetAwaiter().GetResult();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static ArchiveEntry? TryDecode(ArchiveEntryHandle handle, IArchiveEntryScanner? scanner)
    {
        try
        {
            return scanner is not null && handle.IsCurrent ? scanner.ScanEntry(handle.Ordinal) : handle.Decode();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Log.Error($"Failed to load entry {handle.Ordinal}: {exception.Message}");
            return null;
        }
    }

    private static void Publish(
        ArchiveEntryHandle handle,
        ArchiveEntry? entry,
        bool retainData,
        Action<ArchiveEntry>? onEntryPublished)
    {
        if (entry is null)
        {
            return;
        }

        handle.Publish(entry);
        try
        {
            onEntryPublished?.Invoke(entry);
        }
        finally
        {
            if (!retainData)
            {
                handle.ReleaseData();
            }
        }
    }
}

using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Gui.Filter;
using NeoXtractor.Gui.Models;

namespace NeoXtractor.Gui.Archives;

/// <summary>Owns selection cancellation on the UI thread. Explicit viewer loads are independent.</summary>
internal sealed class ArchivePreviewController(
    Func<ArchiveSession, EntryRow, bool> isCurrent,
    Action<EntryRow, ArchiveEntry, bool> apply)
{
    private CancellationTokenSource? _pending;

    public void Cancel() => _pending?.Cancel();

    public async Task ShowAsync(ArchiveSession? session, EntryRow row, Func<ArchiveEntry?, Task> show)
    {
        Cancel();
        if (session is null)
        {
            return;
        }

        using var request = new CancellationTokenSource();
        _pending = request;
        try
        {
            var entry = await LoadAsync(session, row, request.Token);
            if (!request.IsCancellationRequested && isCurrent(session, row))
            {
                await show(entry);
            }
        }
        finally
        {
            if (ReferenceEquals(_pending, request))
            {
                _pending = null;
            }
        }
    }

    public async Task<ArchiveEntry?> LoadAsync(ArchiveSession? session, EntryRow? row,
        CancellationToken cancellationToken = default)
    {
        if (row is null || session is null || cancellationToken.IsCancellationRequested || !isCurrent(session, row))
        {
            return null;
        }
        if (row.Entry is { DataReleased: false } loaded && loaded.GetLoadError() is null)
        {
            return loaded;
        }

        var handle = row.Handle;
        try
        {
            var (entry, hasBipedHead) = await session.RunAsync((_, token) =>
            {
                var decoded = handle.Decode();
                token.ThrowIfCancellationRequested();
                return (decoded, ArchiveEntryFilter.ContainsBipedHead(decoded.Data));
            }, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !isCurrent(session, row))
            {
                return null;
            }
            if (row.Entry is { DataReleased: false } current && current.GetLoadError() is null)
            {
                return current;
            }

            handle.Publish(entry);
            apply(row, entry, hasBipedHead);
            return entry.GetLoadError() is null ? entry : null;
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && isCurrent(session, row))
            {
                row.IsError = true;
                Log.Error($"Failed to load entry {row.Row}: {exception.Message}");
            }
            return null;
        }
    }
}

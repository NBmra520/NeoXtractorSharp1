using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Gui.Filter;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Workers;

namespace NeoXtractor.Gui.Archives;

/// <summary>Owns selection cancellation on the UI thread. Explicit viewer loads are independent.</summary>
internal sealed class ArchivePreviewController(
    Func<ArchiveSession, EntryRow, bool> isCurrent,
    Action<EntryRow, bool> apply)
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
            return session.RememberPreview(row, loaded);
        }

        var handle = row.Handle;
        try
        {
            var (entry, hasBipedHead) = await session.RunAsync((reader, token) =>
            {
                var decoded = reader is RemoteArchiveReader remote ? remote.Decode(row.Row, token) : handle.Decode();
                token.ThrowIfCancellationRequested();
                return (decoded, ArchiveEntryFilter.ContainsBipedHead(decoded.Data));
            }, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !isCurrent(session, row))
            {
                return null;
            }
            if (row.Entry is { DataReleased: false } current && current.GetLoadError() is null)
            {
                return session.RememberPreview(row, current);
            }

            var loadedSuccessfully = entry.GetLoadError() is null;
            if (!loadedSuccessfully && session.Reader.CanReloadEntries)
            {
                entry = entry.WithoutPayload();
            }
            if (row.Entry is { } previous)
            {
                if (loadedSuccessfully && previous.GetLoadError() is null && previous.Filename.Length > 0)
                {
                    entry.Filename = previous.Filename;
                }
                session.BipedHeadEntries.Remove(previous);
            }
            if (hasBipedHead)
            {
                session.BipedHeadEntries.Add(entry);
            }
            handle.Publish(entry);
            row.Entry = entry;
            apply(row, hasBipedHead);
            return loadedSuccessfully && isCurrent(session, row)
                ? session.RememberPreview(row, entry)
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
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

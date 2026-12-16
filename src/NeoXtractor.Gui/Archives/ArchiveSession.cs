using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Gui.Models;

namespace NeoXtractor.Gui.Archives;

internal sealed class ArchiveSession(IArchiveReader reader, string? gameId) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _pending = Task.CompletedTask;
    private Task? _closeTask;

    public IArchiveReader Reader { get; } = reader;

    public string? GameId { get; } = gameId;

    public IWwiseMapping? WwiseIndex { get; set; }
    public HashSet<ArchiveEntry> BipedHeadEntries { get; } = new(ReferenceEqualityComparer.Instance);
    private readonly ArchivePreviewCache _previews = new();

    public static Task<ArchiveSession> OpenAsync(string path, GameConfig? config, CancellationToken token)
    {
        var gameId = config?.GameId;
        var options = new WpkOpenOptions
        {
            MergeCounterpart = config?.WwiseEventMap == true,
            // Resolved names let the initial scan skip known file types.
            RestorePaths = true,
            GameId = gameId,
        };
        return Task.Run(() =>
        {
            var reader = ArchiveFactory.Open(path, config?.CreateNpkReadOptions(), options);
            if (token.IsCancellationRequested)
            {
                reader.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return new ArchiveSession(reader, gameId);
        }, token);
    }

    public ArchiveEntry RememberPreview(EntryRow row, ArchiveEntry entry)
    {
        if (Reader.CanReloadEntries)
        {
            _previews.Touch(row, entry, BipedHeadEntries);
        }
        return entry;
    }

    public void ReleasePreviews() => _previews.ReleaseAll(BipedHeadEntries);

    public Task<T> RunAsync<T>(
        Func<IArchiveReader, CancellationToken, T> operation, CancellationToken cancellationToken = default)
        => RunOperationAsync((reader, token) => Task.FromResult(operation(reader, token)), cancellationToken);

    public Task<T> RunOperationAsync<T>(
        Func<IArchiveReader, CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            var previous = _pending;
            var token = _stopping.Token;
            var current = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                if (!cancellationToken.CanBeCanceled)
                {
                    token.ThrowIfCancellationRequested();
                    return await operation(Reader, token).ConfigureAwait(false);
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
                linked.Token.ThrowIfCancellationRequested();
                return await operation(Reader, linked.Token).ConfigureAwait(false);
            });

            // Keep only a completion signal. Task.WhenAny would also retain the last payload.
            _pending = current.ContinueWith(static _ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return current;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_closeTask ??= CloseAsync(_pending));
        }
    }

    private async Task CloseAsync(Task pending)
    {
        try
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            await pending.ConfigureAwait(false);
            _previews.Clear();
            BipedHeadEntries.Clear();
            WwiseIndex = null;
            _stopping.Dispose();
            Reader.Dispose();
        }
    }
}

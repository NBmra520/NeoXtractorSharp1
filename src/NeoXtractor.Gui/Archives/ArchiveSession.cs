using NeoXtractor.Core.Archives;

namespace NeoXtractor.Gui.Archives;

internal sealed class ArchiveSession(IArchiveReader reader, string? gameId) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _pending = Task.CompletedTask;
    private Task? _closeTask;

    public IArchiveReader Reader { get; } = reader;

    public string? GameId { get; } = gameId;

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

            // A failed caller must not prevent subsequent work or disposal.
            _pending = Task.WhenAny(current);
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
            _stopping.Dispose();
            Reader.Dispose();
        }
    }
}

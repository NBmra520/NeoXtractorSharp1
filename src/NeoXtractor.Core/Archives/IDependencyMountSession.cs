namespace NeoXtractor.Core.Archives;

/// <summary>Owns lazily opened dependencies for one archive session, regardless of container format.</summary>
/// <remarks>
/// Resolve and validate logical references in the calling plugin before requesting a mount.
/// Returned handles are borrowed; the caller must coordinate their use with Clear and Dispose.
/// </remarks>
public interface IDependencyMountSession<TKey, TMount> : IDisposable
    where TKey : notnull
    where TMount : class, IDisposable
{
    /// <summary>Reuse a mount or call the opener. Each successful opener transfers a distinct owned handle.</summary>
    TMount? GetOrMount(TKey key, Func<TKey, TMount?> open);

    /// <summary>Close all mounts and forget misses. The session can be reused.</summary>
    void Clear();
}

/// <summary>Reusable mount cache. Open calls are serialized; a throwing opener is never cached.</summary>
public sealed class DependencyMountSession<TKey, TMount>(
    IEqualityComparer<TKey>? comparer = null, bool cacheMisses = false)
    : IDependencyMountSession<TKey, TMount>
    where TKey : notnull
    where TMount : class, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, TMount?> _mounts = new(comparer);
    private bool _disposed;

    public TMount? GetOrMount(TKey key, Func<TKey, TMount?> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mounts.TryGetValue(key, out var mount)) return mount;
            mount = open(key);
            if (mount is not null || cacheMisses) _mounts.Add(key, mount);
            return mount;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            CloseMounts();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CloseMounts();
        }
    }

    private void CloseMounts()
    {
        List<Exception>? errors = null;
        foreach (var mount in _mounts.Values)
        {
            try { mount?.Dispose(); }
            catch (Exception e) { (errors ??= []).Add(e); }
        }
        _mounts.Clear();
        if (errors is not null) throw new AggregateException("Could not close dependency mounts.", errors);
    }
}

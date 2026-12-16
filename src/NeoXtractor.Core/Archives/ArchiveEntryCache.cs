namespace NeoXtractor.Core.Archives;

/// <summary>
/// Per-reader store of published entries. Decoding stays outside the lock.
/// Parallel readers may look up synthetic entries during a scan's publication.
/// </summary>
public sealed class ArchiveEntryCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, ArchiveEntry> _entries = [];

    public ArchiveEntry? Find(int index)
    {
        lock (_gate)
        {
            return _entries.GetValueOrDefault(index);
        }
    }

    public void Publish(int index, ArchiveEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            _entries[index] = entry;
        }
    }

    public void Release(int index)
    {
        lock (_gate)
        {
            _entries.GetValueOrDefault(index)?.ReleaseData();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    internal ArchiveEntry? FindByName(string path)
    {
        var stem = path.Replace('/', '\\').Split('.', 2)[0];
        lock (_gate)
        {
            // Sparse scans can publish a high ordinal first. Preserve archive order.
            var first = int.MaxValue;
            ArchiveEntry? match = null;
            foreach (var (index, entry) in _entries)
            {
                if (index < first && entry.Basename.Contains(stem, StringComparison.Ordinal))
                {
                    first = index;
                    match = entry;
                }
            }
            return match;
        }
    }
}

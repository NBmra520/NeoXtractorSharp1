using NeoXtractor.Core.Archives;
using NeoXtractor.Gui.Models;

namespace NeoXtractor.Gui.Archives;

/// <summary>UI-thread retention for reloadable previews. Keep the most recent item even if oversized.</summary>
internal sealed class ArchivePreviewCache(long budget = 128L << 20, int capacity = 256)
{
    private sealed record Item(EntryRow Row, ArchiveEntry Entry, long Bytes);

    private readonly LinkedList<Item> _recency = [];
    private readonly Dictionary<EntryRow, LinkedListNode<Item>> _nodes = [];
    private long _bytes;

    public void Touch(EntryRow row, ArchiveEntry entry, HashSet<ArchiveEntry> matches)
    {
        if (_nodes.Remove(row, out var old))
        {
            _recency.Remove(old);
            _bytes -= old.Value.Bytes;
        }
        if (entry.IsSynthetic || entry.DataReleased)
        {
            return;
        }

        var item = new Item(row, entry, entry.Payload.RetainedBytes);
        _nodes.Add(row, _recency.AddLast(item));
        _bytes += item.Bytes;
        while (_nodes.Count > 1 && (_bytes > budget || _nodes.Count > capacity))
        {
            EvictFirst(matches);
        }
    }

    public void Clear()
    {
        _nodes.Clear();
        _recency.Clear();
        _bytes = 0;
    }

    public void ReleaseAll(HashSet<ArchiveEntry> matches)
    {
        while (_recency.Count > 0)
        {
            EvictFirst(matches);
        }
    }

    private void EvictFirst(HashSet<ArchiveEntry> matches)
    {
        var (row, entry, bytes) = _recency.First!.Value;
        _recency.RemoveFirst();
        _nodes.Remove(row);
        _bytes -= bytes;
        if (!row.Handle.IsCurrent || !ReferenceEquals(row.Entry, entry) ||
            !ReferenceEquals(row.Handle.FindCached(), entry))
        {
            return;
        }

        // Detached viewers can still be using the original buffers.
        var metadata = entry.WithoutPayload();
        row.Handle.Publish(metadata);
        row.Entry = metadata;
        if (matches.Remove(entry))
        {
            matches.Add(metadata);
        }
    }
}

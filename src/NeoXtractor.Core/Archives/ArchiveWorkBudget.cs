namespace NeoXtractor.Core.Archives;

/// <summary>Bound estimated in-flight buffers, including intermediate conversion data.</summary>
internal static class ArchiveWorkBudget
{
    private const long Limit = 256L << 20;

    public static long Estimate(ArchiveEntryInfo info) =>
        Math.Clamp(info.StoredLength, 0, Limit) + 3 * Math.Clamp(info.OriginalLength, 0, Limit);

    // A single oversized item runs alone. Zero-byte items still have per-item overhead.
    public static int EndExclusive(int start, int count, Func<int, long> estimate, CancellationToken token)
    {
        var remaining = Limit;
        var end = start;
        while (end < count && remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Clamp(estimate(end), 4096, Limit);
            if (size > remaining)
            {
                break;
            }
            remaining -= size;
            end++;
        }
        return end;
    }
}

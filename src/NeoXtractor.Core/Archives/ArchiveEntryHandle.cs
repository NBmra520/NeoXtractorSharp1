namespace NeoXtractor.Core.Archives;

/// <summary>
/// A reader-issued reference to one entry. Use it while its reader is open
/// and reacquire it if the reader replaces its index.
/// </summary>
public readonly struct ArchiveEntryHandle
{
    private readonly IIndexedArchiveReader _reader;

    public ArchiveEntryHandle(IIndexedArchiveReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, reader.FileCount);
        _reader = reader;
        Ordinal = ordinal;
    }

    internal int Ordinal { get; }

    internal bool BelongsTo(IArchiveReader reader) => ReferenceEquals(_reader, reader);

    /// <summary>Reads current metadata without decoding the payload.</summary>
    public ArchiveEntryInfo Info => _reader.GetEntryInfo(Ordinal);

    public ArchiveEntry? FindCached() => _reader.FindEntryById(Ordinal);

    public ArchiveEntry Decode() => _reader.DecodeEntry(Ordinal);

    public bool SupportsDirectRawRead => _reader is IRawEntrySource;

    public bool IsLoaded => _reader.IsEntryLoaded(Ordinal);

    public void ReleaseData() => _reader.ReleaseEntryData(Ordinal);

    /// <summary>Use a direct source read when available. Container readers retain their own raw export semantics.</summary>
    public ArchiveEntry ReadForExport(bool decoded, ArchiveEntry? previous = null)
    {
        if (!decoded && _reader is IRawEntrySource source)
        {
            return source.ReadRaw(Ordinal);
        }

        var valid = previous?.GetLoadError() is null;
        if (valid && previous is { DataReleased: false })
        {
            return previous;
        }

        var entry = Decode();
        if (valid && previous?.Filename is { Length: > 0 } name)
        {
            entry.Filename = name;
        }
        return entry;
    }

    public ArchiveEntry Load() => _reader.LoadEntry(Ordinal);

    public void Publish(ArchiveEntry entry) => _reader.PublishEntry(Ordinal, entry);

    /// <summary>Creates handles for readers backed by an ordered index.</summary>
    public static IEnumerable<ArchiveEntryHandle> FromIndex(IIndexedArchiveReader reader)
    {
        var count = reader.FileCount;
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            yield return new ArchiveEntryHandle(reader, ordinal);
        }
    }
}

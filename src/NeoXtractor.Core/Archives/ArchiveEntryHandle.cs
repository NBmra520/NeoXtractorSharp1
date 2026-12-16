namespace NeoXtractor.Core.Archives;

/// <summary>
/// A reader-issued reference to one entry. Use it while its reader is open
/// and reacquire it if the reader replaces its index.
/// </summary>
public readonly struct ArchiveEntryHandle
{
    private readonly IIndexedArchiveReader _reader;
    private readonly long _version;

    public ArchiveEntryHandle(IIndexedArchiveReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, reader.FileCount);
        _reader = reader;
        _version = reader.IndexVersion;
        Ordinal = ordinal;
    }

    internal int Ordinal { get; }

    public bool IsCurrent => _reader is not null && _version == _reader.IndexVersion;

    private IIndexedArchiveReader Reader => IsCurrent
        ? _reader
        : throw new InvalidOperationException("The archive index changed. Reacquire the entry handle.");

    internal bool BelongsTo(IArchiveReader reader) => ReferenceEquals(_reader, reader) && IsCurrent;

    /// <summary>Reads current metadata without decoding the payload.</summary>
    public ArchiveEntryInfo Info => Reader.GetEntryInfo(Ordinal);

    public ArchiveEntry? FindCached() => Reader.FindEntryById(Ordinal);

    public ArchiveEntry Decode() => Reader.DecodeEntry(Ordinal);

    public bool SupportsDirectRawRead => Reader is IRawEntrySource;

    public bool IsLoaded => Reader.IsEntryLoaded(Ordinal);

    public void ReleaseData() => Reader.ReleaseEntryData(Ordinal);

    /// <summary>Use a direct source read when available. Container readers retain their own raw export semantics.</summary>
    public ArchiveEntry ReadForExport(bool decoded, ArchiveEntry? previous = null)
    {
        var reader = Reader;
        if (!decoded && reader is IRawEntrySource source)
        {
            return source.ReadRaw(Ordinal);
        }

        var valid = previous?.GetLoadError() is null;
        if (valid && previous is { DataReleased: false })
        {
            return previous;
        }

        var entry = reader.DecodeEntry(Ordinal);
        if (valid && previous?.Filename is { Length: > 0 } name)
        {
            entry.Filename = name;
        }
        return entry;
    }

    public ArchiveEntry Load() => Reader.LoadEntry(Ordinal);

    public void Publish(ArchiveEntry entry) => Reader.PublishEntry(Ordinal, entry);

    /// <summary>Creates handles for readers backed by an ordered index.</summary>
    public static IEnumerable<ArchiveEntryHandle> FromIndex(IIndexedArchiveReader reader)
    {
        var version = reader.IndexVersion;
        var count = reader.FileCount;
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            if (version != reader.IndexVersion)
            {
                throw new InvalidOperationException("The archive index changed during enumeration.");
            }
            yield return new ArchiveEntryHandle(reader, ordinal);
        }
    }
}

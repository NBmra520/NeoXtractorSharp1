namespace NeoXtractor.Core.Archives;

/// <summary>Storage operations for readers backed by an ordered entry table.</summary>
public interface IIndexedArchiveReader : IArchiveReader
{
    /// <summary>Increment when replacing or reordering the table, under exclusive access.</summary>
    long IndexVersion => 0;

    ArchiveEntryHandle IArchiveReader.GetEntryHandle(int ordinal) => new(this, ordinal);

    ArchiveEntryInfo GetEntryInfo(int index);
    bool IsEntryLoaded(int index);
    bool HasEntryData(int index);
    void ReleaseEntryData(int index);
    ArchiveEntry LoadEntry(int index);
    ArchiveEntry? FindEntryById(int index);

    /// <summary>
    /// Decodes an entry without publishing it to the entry cache.
    /// </summary>
    /// <remarks>
    /// Parallel calls are allowed only when CanDecodeConcurrently is true. The
    /// caller owns the returned entry until it is handed back through
    /// <see cref="PublishEntry"/>.
    /// </remarks>
    ArchiveEntry DecodeEntry(int index);

    /// <summary>Publishes an entry produced by <see cref="DecodeEntry"/> into the cache.</summary>
    void PublishEntry(int index, ArchiveEntry entry);
}

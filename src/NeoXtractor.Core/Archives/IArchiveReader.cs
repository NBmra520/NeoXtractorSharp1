namespace NeoXtractor.Core.Archives;

/// <summary>
/// Uniform archive interface implemented by both NPK/EXPK and IDX/WPK readers.
/// Use the archive metadata view for host operations that only need index information.
/// </summary>
public interface IArchiveReader : IDisposable
{
    string FilePath { get; }
    /// <summary>Protect existing loose resources under this directory during export.</summary>
    string? SourceFolder => Directory.Exists(FilePath) ? FilePath : null;
    string ArchiveType { get; }
    int FileCount { get; }

    /// <summary>Enumerates available entries in archive order without decoding their payloads.</summary>
    IEnumerable<ArchiveEntryHandle> EnumerateEntries();

    /// <summary>Returns the row for a format's hashed resource path, or -1.</summary>
    int FindEntryByPathHash(string relativePath) => -1;

    bool IsEntryLoaded(int index);
    bool HasEntryData(int index);
    void ReleaseEntryData(int index);
    ArchiveEntry LoadEntry(int index);
    ArchiveEntry? FindEntryById(int index);

    /// <summary>
    /// Whether entries can be decoded concurrently without changing the results.
    /// </summary>
    /// <remarks>
    /// Formats that chain a single cipher stream across entries report
    /// <c>false</c>; hosts must decode those in index order.
    /// </remarks>
    bool CanDecodeConcurrently { get; }

    /// <summary>
    /// Decodes an entry without publishing it to the entry cache.
    /// </summary>
    /// <remarks>
    /// Implementations must be safe to call from several threads at once. The
    /// caller owns the returned entry until it is handed back through
    /// <see cref="PublishEntry"/>.
    /// </remarks>
    ArchiveEntry DecodeEntry(int index);

    /// <summary>Publishes an entry produced by <see cref="DecodeEntry"/> into the cache.</summary>
    void PublishEntry(int index, ArchiveEntry entry);
}

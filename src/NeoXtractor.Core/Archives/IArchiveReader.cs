namespace NeoXtractor.Core.Archives;

/// <summary>
/// Read-only entry navigation shared by archives and loose resource folders.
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

    /// <summary>
    /// Whether entries can be decoded concurrently without changing the results.
    /// </summary>
    /// <remarks>
    /// Formats that chain a single cipher stream across entries report
    /// <c>false</c>; hosts must decode those in index order.
    /// </remarks>
    bool CanDecodeConcurrently { get; }

    /// <summary>Whether a previously loaded row can be read again in arbitrary order.</summary>
    bool CanReloadEntries => CanDecodeConcurrently;

    /// <summary>Returns a handle for the current index. Reacquire after replacing the index.</summary>
    ArchiveEntryHandle GetEntryHandle(int ordinal);
}

using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Mapping;

/// <summary>
/// Game-specific IDX path lookup. Plugins register <see cref="IGameMappingSupport"/>
/// on their game definition to provide restoration and Wwise integration.
/// </summary>
/// <remarks>Plugins can use <see cref="VfsPathRestorer"/> with their own path index.</remarks>
public interface IPathMappingSupport
{
    /// <summary>Restores entry names in <paramref name="archive"/>; returns the number renamed.</summary>
    int RestorePaths(IPathMappedArchive archive, IReadOnlyList<string>? thyPaths = null, string? pathIndexPath = null);

    /// <summary>Returns the available VFS name tables in base-to-hot order.</summary>
    IReadOnlyList<string> FindNameTables(string idxPath, bool requireItemTable);

    /// <summary>Reads the key to MD5 map from a VFS name table.</summary>
    IReadOnlyDictionary<uint, string> ReadNameTableKeys(string path);

    /// <summary>Hash used to look up a vfs path in the name tables.</summary>
    uint HashPath(string path);
}

/// <summary>Full game mapping surface used by the GUI.</summary>
public interface IGameMappingSupport : IPathMappingSupport
{
    /// <summary>Name table found next to <paramref name="idxPath"/>, when discoverable.</summary>
    string? GuessThyPath(string idxPath);

    /// <summary>Path index bundled with the application, when the game ships one.</summary>
    string? BundledPathIndexPath();

    /// <summary>Creates the Wwise mapping state for one dialog session.</summary>
    IWwiseMapping CreateWwiseMapping();
}

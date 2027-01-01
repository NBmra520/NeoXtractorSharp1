using NeoXtractor.Core.Archives;
using System.Diagnostics;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Python;
using NeoXtractor.Core.Audio.Wwise.Mapping;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Plugin.IdentityV.Id5Mapping;

/// <summary>
/// Restore original resource paths for IDX rows from THFB (.thy/.thh) tables
/// and the bundled path index (id5mapping/paths/path_restore.py).
/// </summary>
public static class PathRestorer
{
    private static PathHashIndex? _cache;
    private static bool _cacheInitialized;
    private static readonly Lock CacheGate = new();

    // The dialog passes the bundled path explicitly, so without this every
    // "apply" reloaded the 24 MB index and rebuilt 800k+ entries.
    private static string? _customPath;
    private static PathHashIndex? _customCache;
    private static string? _cacheSourcePath;

    /// <summary>Bundled path index (id5mapping/paths/path_index.bin), or null.</summary>
    public static string? BundledPathIndexPath() => FindBundledIndexPath();

    private static string? FindBundledIndexPath()
    {
        foreach (var root in AssetPaths.SearchRoots())
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(root, "id5mapping", "paths", "path_index.bin"),
                         // Data shipped inside the plugin folder.
                         Path.Combine(root, "plugins", "IdentityV", "data", "path_index.bin"),
                         Path.Combine(root, "data", "path_index.bin"),
                         Path.Combine(root, "path_index.bin"),
                     })
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Load the bundled path index, or <paramref name="path"/> when the caller
    /// picked a different path_index.bin.
    /// </summary>
    public static PathHashIndex? GetPathIndex(string? path = null)
    {
        if (!string.IsNullOrEmpty(path))
        {
            var full = Path.GetFullPath(path);
            lock (CacheGate)
            {
                if (_customCache is not null && string.Equals(_customPath, full, StringComparison.OrdinalIgnoreCase))
                {
                    return _customCache;
                }
                if (_cache is not null && string.Equals(_cacheSourcePath, full, StringComparison.OrdinalIgnoreCase))
                {
                    _customPath = full;
                    _customCache = _cache;
                    return _cache;
                }
            }

            var started = Stopwatch.StartNew();
            PathHashIndex loaded;
            try
            {
                loaded = new PathHashIndex(full);
            }
            catch (Exception exc)
            {
                Log.Error($"Failed to load path index {full}: {exc.Message}");
                return null;
            }

            lock (CacheGate)
            {
                _customPath = full;
                _customCache = loaded;
            }
            Log.Info($"Path index loaded: {loaded.N} keys from {full} in {started.Elapsed.TotalMilliseconds:F1} ms");
            return loaded;
        }

        lock (CacheGate)
        {
            if (_cacheInitialized)
            {
                return _cache;
            }
            _cacheInitialized = true;
            var started = Stopwatch.StartNew();
            var bundledPath = FindBundledIndexPath();
            if (bundledPath is null)
            {
                Log.Warning("Path index not found (id5mapping/paths/path_index.bin)");
                return null;
            }
            try
            {
                _cache = new PathHashIndex(bundledPath);
                _cacheSourcePath = Path.GetFullPath(bundledPath);
                Log.Info($"Path index loaded: {_cache.N} keys, {new FileInfo(bundledPath).Length} bytes in {started.Elapsed.TotalMilliseconds:F1} ms");
            }
            catch (Exception exc)
            {
                Log.Error($"Failed to load path index {bundledPath}: {exc.Message}");
            }
            return _cache;
        }
    }

    private static WwiseEventIndex? _wwiseCache;
    private static bool _wwiseInitialized;
    private static readonly Lock WwiseGate = new();

    /// <summary>
    /// Bundled Wwise event hash index (id5mapping/wwise/), or null when the
    /// asset is not shipped next to the application.
    /// </summary>
    public static WwiseEventIndex? GetWwiseEventIndex()
    {
        lock (WwiseGate)
        {
            if (_wwiseInitialized)
            {
                return _wwiseCache;
            }
            _wwiseInitialized = true;
            var path = IdentityVWwiseIndex.BundledIndexPath();
            if (path is null)
            {
                Log.Warning("Wwise event index not found (id5mapping/wwise)");
                return null;
            }
            try
            {
                var index = new WwiseEventIndex();
                index.LoadHashIndex(path);
                _wwiseCache = index;
            }
            catch (Exception exc)
            {
                Log.Error($"Failed to load Wwise event index {path}: {exc.Message}");
            }
            return _wwiseCache;
        }
    }

    /// <summary>
    /// Name every IDX row whose md5 matches a THFB record resolved through the
    /// bundled path index. Returns the count of renamed rows.
    /// </summary>
    public static int RestoreArchivePaths(
        IPathMappedArchive reader,
        IReadOnlyList<string>? thyPaths = null,
        string? pathIndexPath = null)
    {
        var started = Stopwatch.StartNew();
        var idxPath = reader.IndexPath;
        if (idxPath is null)
        {
            return 0;
        }
        var stem = Path.GetFileNameWithoutExtension(idxPath).ToLowerInvariant();
        if (stem == "wwise")
        {
            return 0; // labelled by the dedicated Wwise event mapping instead
        }

        var index = GetPathIndex(pathIndexPath);
        var restored = index is null
            ? 0
            : VfsPathRestorer.Restore(
                reader,
                thyPaths ?? IdentityVHashTablePaths.FindForArchive(idxPath, requireCompanion: true),
                index.ForPackage(stem));

        // `script` modules carry their own path; use it where the tables did not.
        if (stem == "script")
        {
            restored += RestoreScriptBytecodePaths(reader, stem);
        }

        Log.Info($"Path restore: {restored}/{reader.FileCount} entries named for {Path.GetFileName(idxPath)} in {started.Elapsed.TotalMilliseconds:F1} ms");
        return restored;
    }

    /// <summary>
    /// Name still-hashed `script` rows from the marshal header of their bytecode.
    ///
    /// The `script` package ships compiled modules (.nxs) whose marshal dump
    /// keeps the original source path in co_filename (for example
    /// lib\anyio\from_thread.py). Those modules are absent from the THFB tables,
    /// so without this fallback their rows would stay md5-named.
    /// </summary>
    private static int RestoreScriptBytecodePaths(IArchiveIndexEditor reader, string package)
    {
        var restored = 0;
        for (var position = 0; position < reader.FileCount; position++)
        {
            var record = reader.GetEntryInfo(position);
            if (record.Filename != record.IndexHash)
            {
                continue;
            }

            ArchiveEntry entry;
            try
            {
                entry = reader.LoadEntry(position);
            }
            catch (Exception)
            {
                continue;
            }
            if (entry is null)
            {
                continue;
            }

            string? source;
            try
            {
                source = MarshalCodeReader.ReadFilename(entry.GetExportData(decoded: false));
            }
            catch (Exception)
            {
                continue;
            }
            if (source is null || !source.EndsWith(".py", StringComparison.Ordinal))
            {
                continue;
            }
            var relative = source.Replace('\\', '/');
            if (relative.StartsWith('/') || relative.Contains(':'))
            {
                continue;
            }

            var name = $"{package}/{Path.ChangeExtension(relative, ".nxs")}";
            reader.RenameEntry(position, name);
            entry.Extension = "nxs";
            restored++;
        }

        if (restored > 0)
        {
            Log.Info($"Path restore: {restored} script rows named from their bytecode");
        }
        return restored;
    }
}

using System.Buffers;
using System.Buffers.Binary;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.VFSHashTable;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Mapping;

/// <summary>Restores archive names from THFB tables and a caller-supplied path index.</summary>
public static class VfsPathRestorer
{
    /// <summary>
    /// Renames matching rows and returns the number changed. Tables loaded later
    /// take precedence when more than one resolves the same stored MD5.
    /// </summary>
    public static int Restore(IArchiveIndexEditor archive, IEnumerable<string> tablePaths, IVfsPathIndex index)
    {
        // Keep MD5s binary while joining the archive to the larger THFB tables.
        var paths = new Dictionary<UInt128, string?>(archive.FileCount);
        var hashes = new List<(int Row, UInt128 Hash)>(archive.FileCount);
        Span<byte> bytes = stackalloc byte[16];
        for (var row = 0; row < archive.FileCount; row++)
        {
            var hash = archive.GetEntryInfo(row).IndexHash;
            if (hash is { Length: 32 } && Convert.FromHexString(hash, bytes, out _, out _) == OperationStatus.Done)
            {
                var id = BinaryPrimitives.ReadUInt128LittleEndian(bytes);
                paths.TryAdd(id, null);
                hashes.Add((row, id));
            }
        }

        foreach (var tablePath in tablePaths)
        {
            VfsHashTable.RowTable rows;
            try
            {
                rows = VfsHashTable.OpenRows(tablePath);
            }
            catch (Exception exception) when (
                exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Error($"Failed to read THFB table {tablePath}: {exception.Message}");
                continue;
            }

            var found = 0;
            for (var i = 0; i < rows.Count; i++)
            {
                var id = BinaryPrimitives.ReadUInt128LittleEndian(rows.Md5(i));
                if (paths.ContainsKey(id) && rows.Item(i) is { } item && index.Lookup(rows.Key(i), item) is { } path)
                {
                    paths[id] = path;
                    found++;
                }
            }
            Log.Info($"Path restore: {found}/{rows.Count} rows resolved from {Path.GetFileName(tablePath)}");
        }

        var restored = 0;
        foreach (var (row, hash) in hashes)
        {
            if (paths[hash] is { } path && archive.RenameEntry(row, path))
            {
                restored++;
            }
        }
        return restored;
    }
}

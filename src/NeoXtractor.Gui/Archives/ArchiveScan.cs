using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Gui.Filter;

namespace NeoXtractor.Gui.Archives;

internal static class ArchiveScan
{
    private const long CollectionThresholdBytes = 256L * 1024 * 1024;

    public static bool NeedsInitialScan(string displayName, string indexedName, bool wwise)
    {
        var extension = Path.GetExtension(displayName).TrimStart('.').ToLowerInvariant();
        var indexedExtension = Path.GetExtension(indexedName).TrimStart('.').ToLowerInvariant();
        if (extension.Length == 0)
        {
            extension = indexedExtension;
        }

        if (wwise && (extension is "bnk" or "wem" || indexedExtension is "bnk" or "wem"))
        {
            return true;
        }

        return Detection.GetFileCategory(extension) == ArchiveEntryCategories.Other &&
            extension is not ("txt" or "json" or "xml" or "lua" or "py" or "nxs" or "wem" or "nbs" or "mp4" or "wav" or "ogg");
    }

    public static HashSet<ArchiveEntry> LoadEntries(
        IArchiveReader reader, IReadOnlyList<int> indices, CancellationToken cancellationToken,
        Action<int>? reportProgress = null)
    {
        var matches = new HashSet<ArchiveEntry>(ReferenceEqualityComparer.Instance);
        foreach (var index in indices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RememberBipedHead(reader.GetEntryHandle(index).FindCached());
        }

        var published = 0;
        long releasedBytes = 0;
        var degree = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        ParallelEntryLoader.Load(reader, indices, degree, cancellationToken, retainData: false, entry =>
        {
            // Payloads become reclaimable after publication. Keep the existing collection
            // threshold for long scans that release many large arrays.
            RememberBipedHead(entry);
            releasedBytes += entry.FileOriginalLength;
            if (releasedBytes > CollectionThresholdBytes)
            {
                releasedBytes = 0;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }

            if ((++published & 127) == 0)
            {
                reportProgress?.Invoke(published);
            }
        });
        return matches;

        void RememberBipedHead(ArchiveEntry? entry)
        {
            if (entry is not null && ArchiveEntryFilter.ContainsBipedHead(entry.Data))
            {
                matches.Add(entry);
            }
        }
    }

    public static IWwiseMapping? LoadWwiseMapping(
        IPathMappedArchive archive, string path, bool dedupeMedia, CancellationToken cancellationToken)
    {
        var mapping = PathMapping.Resolve(archive.GameId)?.CreateWwiseMapping();
        if (mapping is null)
        {
            return null;
        }

        mapping.LoadBundledIndex();
        mapping.AutodetectThy(path);
        cancellationToken.ThrowIfCancellationRequested();
        mapping.MountArchiveBanks(archive);
        cancellationToken.ThrowIfCancellationRequested();
        mapping.ExpandBanks(archive, dedupeMedia);
        cancellationToken.ThrowIfCancellationRequested();
        mapping.ApplyBankLabels(archive);
        return mapping;
    }
}

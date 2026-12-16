using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Gui.Filter;
using NeoXtractor.Gui.ViewModels;

namespace NeoXtractor.Gui.Archives;

internal static class ArchiveScan
{
    public static bool IsWwiseArchive(string? path) =>
        string.Equals(Path.GetFileNameWithoutExtension(path), "wwise", StringComparison.OrdinalIgnoreCase);

    public static int[] Plan(IArchiveReader reader, ArchiveListViewModel entries, bool expandWwise) =>
        entries.Rows.Where(row => !reader.CanDecodeConcurrently ||
            NeedsInitialScan(row.DisplayName, row.IndexedName, expandWwise) ||
            entries.NeedsContentToFilter(row)).Select(row => row.Row).ToArray();

    public static async Task ScanAsync(ArchiveSession session, int[] indices,
        CancellationToken cancellationToken, Action<int> progress)
    {
        var matches = await session.RunAsync((reader, token) => LoadEntries(reader, indices, token, progress),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        session.BipedHeadEntries.UnionWith(matches);
    }

    public static bool NeedsInitialScan(string displayName, string indexedName, bool wwise)
    {
        var extension = Path.GetExtension(displayName).TrimStart('.').ToLowerInvariant();
        var indexedExtension = wwise || extension.Length == 0
            ? Path.GetExtension(indexedName).TrimStart('.').ToLowerInvariant()
            : string.Empty;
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
        var degree = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        ParallelEntryLoader.Load(reader, indices, degree, cancellationToken, retainData: !reader.CanReloadEntries, entry =>
        {
            RememberBipedHead(entry);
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

    public static Task<IWwiseMapping?> LoadWwiseMappingAsync(ArchiveSession session, string path,
        bool dedupeMedia, CancellationToken cancellationToken) =>
        session.RunAsync((reader, token) =>
        {
            var archive = (IPathMappedArchive)reader;
            var mapping = LoadWwiseMapping(archive, path, dedupeMedia, token);
            if (!reader.CanReloadEntries)
            {
                return mapping;
            }
            foreach (var handle in archive.EnumerateEntries())
            {
                token.ThrowIfCancellationRequested();
                if (handle.FindCached() is { DataReleased: false, IsSynthetic: false })
                {
                    handle.ReleaseData();
                }
            }
            return mapping;
        }, cancellationToken);

    private static IWwiseMapping? LoadWwiseMapping(
        IPathMappedArchive archive, string path, bool dedupeMedia, CancellationToken cancellationToken)
    {
        var mapping = archive.Mapping?.CreateWwiseMapping();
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

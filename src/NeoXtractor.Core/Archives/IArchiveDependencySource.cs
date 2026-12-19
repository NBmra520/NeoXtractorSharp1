namespace NeoXtractor.Core.Archives;

/// <summary>Resolves references outside the visible archive without adding those resources to its file list.</summary>
public interface IArchiveDependencySource
{
    byte[]? ReadDependency(string logicalPath, CancellationToken cancellationToken);
    IReadOnlyList<string> MountedDependencyPackages { get; }
}

/// <summary>Reads a logical resource from the visible index first, then an optional dependency source.</summary>
public static class ArchiveDependencyResolver
{
    public static byte[]? ReadResource(this IArchiveReader archive, string logicalPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentException.ThrowIfNullOrEmpty(logicalPath);
        cancellationToken.ThrowIfCancellationRequested();

        var index = archive.FindEntryByPathHash(logicalPath);
        if (index >= 0)
        {
            var entry = archive.GetEntryHandle(index).Decode();
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.GetLoadError() is null && entry.Data.Length > 0) return entry.Data;
        }

        return (archive as IArchiveDependencySource)?.ReadDependency(logicalPath, cancellationToken);
    }
}

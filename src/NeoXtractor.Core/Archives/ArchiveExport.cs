namespace NeoXtractor.Core.Archives;

public readonly record struct ArchiveExportItem(ArchiveEntryHandle Handle, string DisplayName, ArchiveEntry? Cached = null,
    string? FallbackName = null);

public sealed record ArchiveExportOptions
{
    public bool Decoded { get; init; } = true;
    public bool TexturesToPng { get; init; }
    public string AudioTarget { get; init; } = "origin";
    public string VideoTarget { get; init; } = "origin";
    public string? GameId { get; init; }
    public string? NbsOnlyTarget { get; init; }
    public int Jobs { get; init; }
}

public sealed record ArchiveExportFailure(int Index, string Filename, string Message);

public readonly record struct ArchiveExportUpdate(int Completed, int Exported, bool Succeeded);

/// <summary>Counts refer to input entries. A failed bank may have more than one track failure.</summary>
public sealed record ArchiveExportResult(int Exported, int Encrypted, int Skipped, int Failed,
    IReadOnlyList<ArchiveExportFailure> Failures)
{
    public int FilesWritten { get; init; }
    public int FilesRenamed { get; init; }
}

public static class ArchiveExport
{
    /// <summary>Items must belong to the current index of reader. Progress is serialized on worker threads.</summary>
    public static async Task<ArchiveExportResult> RunAsync(
        IArchiveReader reader, IReadOnlyList<ArchiveExportItem> items, string destination,
        ArchiveExportOptions options, CancellationToken cancellationToken,
        IProgress<ArchiveExportUpdate>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options.NbsOnlyTarget is not null && (!options.Decoded || options.NbsOnlyTarget is not ("mkv" or "mp3")))
        {
            throw new ArgumentException("NBS conversion requires decoded MKV or MP3 output.", nameof(options));
        }

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.Handle.BelongsTo(reader))
            {
                throw new ArgumentException("Export items must belong to the active archive.", nameof(items));
            }
        }

        var root = Path.GetFullPath(destination);
        if (reader.SourceFolder is { } folder && Directory.Exists(reader.FilePath) &&
            Path.GetRelativePath(folder, root) == ".")
        {
            throw new ArgumentException("Choose an output folder different from the source folder.");
        }
        Directory.CreateDirectory(root);
        var batch = new BatchExport(options.Jobs, reader.SourceFolder);
        var failures = new List<ArchiveExportFailure>();
        var gate = new Lock();
        var completed = 0;
        var exported = 0;
        var skipped = 0;
        var encrypted = 0;
        var concurrent = reader.CanDecodeConcurrently;
        var writer = new ArchiveEntryWriter(root, options, batch, concurrent && items.Count == 1);

        await batch.RunAsync(items.Count, concurrent, i => BatchExport.Estimate(items[i].Handle.Info),
            async (i, token) =>
            {
                var item = items[i];
                var outcome = await writer.WriteAsync(item, i, token).ConfigureAwait(false);
                lock (gate)
                {
                    if (outcome.Errors is { Count: > 0 } errors)
                    {
                        foreach (var message in errors)
                        {
                            failures.Add(new ArchiveExportFailure(item.Handle.Ordinal, item.DisplayName, message));
                        }
                    }
                    else if (outcome.Written)
                    {
                        exported++;
                        if (outcome.Encrypted)
                        {
                            encrypted++;
                        }
                    }
                    else
                    {
                        skipped++;
                    }
                    completed++;
                    progress?.Report(new ArchiveExportUpdate(completed, exported, outcome.Written));
                }
            }, cancellationToken).ConfigureAwait(false);

        return new ArchiveExportResult(exported, encrypted, skipped, completed - exported - skipped, failures)
        {
            FilesWritten = batch.FilesWritten,
            FilesRenamed = batch.FilesRenamed
        };
    }
}

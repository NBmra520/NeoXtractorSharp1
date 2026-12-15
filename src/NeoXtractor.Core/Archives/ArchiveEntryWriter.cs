using System.Collections.Concurrent;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Video.NewBasis;

namespace NeoXtractor.Core.Archives;

internal readonly record struct EntryWriteResult(bool Written, bool Encrypted = false,
    IReadOnlyCollection<string>? Errors = null);

internal sealed class ArchiveEntryWriter(string root, ArchiveExportOptions options, BatchExport batch, bool parallelTracks)
{
    public async ValueTask<EntryWriteResult> WriteAsync(ArchiveExportItem request, int item, CancellationToken token)
    {
        try
        {
            var entry = request.Handle.ReadForExport(options.Decoded, request.Cached);
            token.ThrowIfCancellationRequested();
            if (entry.GetLoadError() is { } error)
            {
                return new EntryWriteResult(false, Errors: [error]);
            }
            if (options.NbsOnlyTarget is not null && !entry.Extension.Equals("nbs", StringComparison.OrdinalIgnoreCase))
            {
                return default;
            }
            return await WritePayloadAsync(entry, request, item, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return new EntryWriteResult(false, Errors: [exception.Message]);
        }
    }

    private async ValueTask<EntryWriteResult> WritePayloadAsync(ArchiveEntry entry, ArchiveExportItem request,
        int item, CancellationToken cancellationToken)
    {
        var success = new EntryWriteResult(true, entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Encrypted));
        Task WriteFile(string path, byte[] data) => batch.WriteAsync(path, data, item, cancellationToken);

        var filename = entry.GetExportFilename(options.Decoded);
        if (options.Decoded)
        {
            filename = AudioBank.ResolveWemPath(filename, options.GameId);
        }
        var relative = ArchiveExportPath.FromEntryName(filename, request.FallbackName ?? "_");
        var output = Path.Combine(root, relative);

        if (options.NbsOnlyTarget is { } kind)
        {
            var video = Nbs.Parse(entry.Data);
            var payload = kind == "mp3" ? video.Audio?.Mp3 : Nbs.ToMkv(video);
            if (payload is null)
            {
                return default;
            }
            await WriteFile(Path.ChangeExtension(output, kind), payload);
            return success;
        }

        if (options.Decoded)
        {
            var extension = entry.Extension.ToLowerInvariant();
            if (options.AudioTarget != "origin" && extension == "wem")
            {
                var clip = new AudioClip(entry.Data, "wem").ConvertTo(options.AudioTarget);
                await WriteFile(Path.ChangeExtension(output, clip.Extension), clip.Data);
                return success;
            }

            if (options.AudioTarget != "origin" && AudioBank.IsBankExtension(extension))
            {
                var bank = AudioBank.Open(entry.Data, options.GameId, entry.Filename);
                var folder = Path.Combine(Path.GetDirectoryName(output) ?? root, Path.GetFileNameWithoutExtension(output));
                var errors = new ConcurrentQueue<string>();
                await batch.ExportTracksAsync(bank, folder, options.AudioTarget, errors.Enqueue,
                    cancellationToken, item, parallelTracks);
                if (!errors.IsEmpty)
                {
                    return new EntryWriteResult(false, Errors: errors);
                }
                return success;
            }

            if (options.VideoTarget != "origin" && extension == "nbs")
            {
                await WriteFile(Path.ChangeExtension(output, options.VideoTarget), ExportFormats.NbsVideo(entry.Data, options.VideoTarget));
                return success;
            }
        }

        await batch.WriteEntryAsync(output, entry, options.Decoded, options.TexturesToPng, item, cancellationToken);
        return success;
    }
}

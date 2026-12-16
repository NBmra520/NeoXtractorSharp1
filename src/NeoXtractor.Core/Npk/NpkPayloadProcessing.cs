using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Npk;

/// <summary>Removes NeoX resource wrappers and detects the decoded payload format.</summary>
public static class NpkPayloadProcessing
{
    public static void Process(ArchiveEntry entry, string entryPath,
        Func<ArchiveEntry, string, NpkPayloadLayer?>? unwrap = null)
    {
        entry.ResetLayers();
        string? outputFilename = null;
        var finished = false;

        bool TryGameLayer(ArchiveEntry current, string path)
        {
            var layer = unwrap?.Invoke(current, path);
            if (layer is null)
            {
                return false;
            }

            if (layer.IsDecodedView)
            {
                current.SourceData = current.Data;
                current.HasDecodedView = true;
                current.SourceExtension = Path.GetExtension(path).TrimStart('.');
                finished = true;
            }
            current.Data = layer.Data;
            outputFilename = layer.OutputFilename ?? outputFilename;
            if (layer.IsEncrypted)
            {
                finished = true;
                current.DataFlags |= ArchiveEntryDataFlags.Encrypted;
                return false;
            }
            current.UnwrapLayers.Add(layer.Name);
            return !layer.IsDecodedView;
        }

        PayloadPipeline.Unwrap(entry, entryPath, afterCompression: unwrap is null ? null : TryGameLayer);
        if (!finished)
        {
            PayloadPipeline.ProcessFormat(entry);
            if (entry.HasDecodedView && Path.GetExtension(entryPath) is { Length: > 1 } extension)
            {
                entry.SourceExtension = extension[1..];
            }
        }
        if (outputFilename is not null)
        {
            entry.Filename = outputFilename;
            entry.Extension = Path.GetExtension(outputFilename).TrimStart('.');
            entry.Category = Detection.GetFileCategory(entry.Extension);
            if (finished && entry.HasDecodedView && entry.SourceExtension.Length == 0)
            {
                entry.SourceExtension = entry.Extension;
            }
        }
        Log.Debug($"Entry {entry.Filename}: {entry.Category}");
    }
}

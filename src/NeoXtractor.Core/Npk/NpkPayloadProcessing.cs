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
        var encrypted = false;

        bool TryGameLayer(ArchiveEntry current, string path)
        {
            var layer = unwrap?.Invoke(current, path);
            if (layer is null)
            {
                return false;
            }

            current.Data = layer.Data;
            outputFilename = layer.OutputFilename ?? outputFilename;
            if (layer.IsEncrypted)
            {
                encrypted = true;
                current.DataFlags |= ArchiveEntryDataFlags.Encrypted;
                return false;
            }
            current.UnwrapLayers.Add(layer.Name);
            return true;
        }

        PayloadPipeline.Unwrap(entry, entryPath, afterCompression: unwrap is null ? null : TryGameLayer);
        if (!encrypted)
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
        }
        Log.Debug($"Entry {entry.Filename}: {entry.Category}");
    }
}

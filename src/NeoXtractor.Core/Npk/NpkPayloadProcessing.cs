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
        entry.UnwrapLayers.Clear();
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
        if (encrypted)
        {
            ApplyFilename(entry, outputFilename);
            return;
        }

        var binary = Detection.IsBinary(entry.Data);
        if (!binary)
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Text;
        }

        var processed = FormatRegistry.ProcessEntryWithProcessors(entry);
        if (processed && !Detection.IsBinary(entry.Data))
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Text;
        }

        if (outputFilename is null)
        {
            entry.Extension = Detection.GetExt(entry.Data, entry.DataFlags);
        }
        else
        {
            ApplyFilename(entry, outputFilename);
        }
        var category = Detection.GetFileCategory(entry.Extension);

        Log.Debug($"Entry {entry.Filename}: {category}");
    }

    private static void ApplyFilename(ArchiveEntry entry, string? filename)
    {
        if (filename is not null)
        {
            entry.Filename = filename;
            entry.Extension = Path.GetExtension(filename).TrimStart('.');
        }
    }
}

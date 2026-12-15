using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Cli;

internal static class ImageCommand
{
    /// <summary>Convert a compressed texture (or one archive entry) to PNG via the kernel.</summary>
    public static int Run(Dictionary<string, string> options)
    {
        var file = ArchiveCommandOptions.RequireFile(options);
        byte[] data;
        string extension;

        if (options.TryGetValue("entry", out var entrySpec))
        {
            using var archive = ArchiveFactory.Open(file, ArchiveCommandOptions.BuildReadOptions(options), new WpkOpenOptions
            {
                GameId = options.GetValueOrDefault("game"),
                MergeCounterpart = options.ContainsKey("merge-counterpart"),
                RestorePaths = options.ContainsKey("restore-paths"),
            });

            ArchiveEntry? entry = null;
            if (int.TryParse(entrySpec, out var entryId))
            {
                entry = archive.GetEntryHandle(entryId).Load();
            }
            else
            {
                foreach (var candidate in archive.EnumerateEntries())
                {
                    if (!candidate.Info.Filename.Contains(entrySpec, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    entry = candidate.Load();
                    break;
                }
            }
            if (entry is null)
            {
                throw new ArgumentException($"Entry not found: {entrySpec}");
            }
            data = entry.Data;
            extension = entry.Extension;
        }
        else
        {
            data = File.ReadAllBytes(file);
            extension = options.GetValueOrDefault("ext") ?? Path.GetExtension(file).TrimStart('.');
        }

        var image = TextureConverter.Convert(data, extension);
        var output = options.GetValueOrDefault("out") ?? Path.ChangeExtension(file, ".png");
        File.WriteAllBytes(output, image.ToPngBytes());
        Console.WriteLine($"{image.Width}x{image.Height} RGBA -> {output}");
        return 0;
    }
}

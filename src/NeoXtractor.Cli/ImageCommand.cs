using System.Buffers.Binary;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Cli;

internal static class ImageCommand
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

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
                MergeCounterpart = options.ContainsKey("merge-counterpart"),
                RestorePaths = options.ContainsKey("restore-paths"),
            });

            ArchiveEntry? entry = null;
            if (int.TryParse(entrySpec, out var entryId))
            {
                entry = archive.LoadEntry(entryId);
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
            data = DecodeLooseFile(options, File.ReadAllBytes(file));
            extension = options.GetValueOrDefault("ext") ?? Path.GetExtension(file).TrimStart('.');
        }

        var output = options.GetValueOrDefault("out") ?? Path.ChangeExtension(file, ".png");
        if (!TextureConverter.Supports(data, extension))
        {
            if (TryReadPngSize(data, out var width, out var height))
            {
                File.WriteAllBytes(output, data);
                Console.WriteLine($"{width}x{height} PNG -> {output}");
                return 0;
            }

            var flags = Detection.IsBinary(data) ? ArchiveEntryDataFlags.None : ArchiveEntryDataFlags.Text;
            var sniffed = Detection.GetExt(data, flags);
            if (!sniffed.Equals(extension, StringComparison.OrdinalIgnoreCase) &&
                TextureConverter.Supports(data, sniffed))
            {
                extension = sniffed;
            }
        }

        var image = TextureConverter.Convert(data, extension);
        File.WriteAllBytes(output, image.ToPngBytes());
        Console.WriteLine($"{image.Width}x{image.Height} RGBA -> {output}");
        return 0;
    }

    private static byte[] DecodeLooseFile(Dictionary<string, string> options, byte[] data)
    {
        if (options.TryGetValue("game", out var gameId) && gameId.Length > 0)
        {
            if (GamePlugins.Get(gameId) is not { } plugin)
            {
                throw new ArgumentException($"unknown game plugin: {gameId}");
            }

            return plugin is ILooseFileDecoder decoder ? decoder.DecodeLoose(data) ?? data : data;
        }

        foreach (var plugin in GamePlugins.Installed)
        {
            if (plugin is ILooseFileDecoder decoder && decoder.DecodeLoose(data) is { } decoded)
            {
                return decoded;
            }
        }

        return data;
    }

    private static bool TryReadPngSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24 || !data.StartsWith(PngSignature) || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        return width > 0 && height > 0;
    }
}

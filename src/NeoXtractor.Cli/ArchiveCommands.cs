using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Wpk;

namespace NeoXtractor.Cli;

internal static class ArchiveCommands
{
    public static int Info(Dictionary<string, string> options)
    {
        using var archive = Open(options);
        Console.WriteLine($"File:        {archive.FilePath}");
        Console.WriteLine($"Type:        {archive.ArchiveType}");
        Console.WriteLine($"Entries:     {archive.FileCount}");
        if (archive is NpkFile npk)
        {
            Console.WriteLine($"Var1:        {npk.Var1}");
            Console.WriteLine($"EncryptMode: {npk.EncryptMode}");
            Console.WriteLine($"HashMode:    {npk.HashMode}");
            Console.WriteLine($"IndexOffset: 0x{npk.IndexOffset:X}");
            Console.WriteLine($"InfoSize:    {npk.InfoSize}");
        }
        else if (archive is IdxWpkFile wpk)
        {
            Console.WriteLine($"Mode:        {wpk.Mode}");
            Console.WriteLine($"BaseDir:     {wpk.BaseDir}");
            Console.WriteLine($"Counterpart: {wpk.CounterpartIdxPath ?? "none"}");
        }
        return 0;
    }

    public static int List(Dictionary<string, string> options)
    {
        using var npk = Open(options);
        var filter = options.GetValueOrDefault("filter");
        Console.WriteLine($"{"ID",-8}{"Name",-56}{"Offset",-14}{"Length",-12}{"OrigLen",-12}{"Compression",-12}Encryption");
        var ordinal = -1;
        foreach (var handle in npk.EnumerateEntries())
        {
            ordinal++;
            var index = handle.Info;
            var displayName = AudioBank.ResolveWemPath(index.Filename, options.GetValueOrDefault("game"));
            if (!Matches(index.Filename, filter) && !Matches(displayName, filter))
            {
                continue;
            }
            Console.WriteLine(
                $"{ordinal,-8}{Trim(displayName, 54),-56}{"0x" + index.Offset.ToString("X8"),-14}" +
                $"{index.StoredLength,-12}{index.OriginalLength,-12}{index.Compression,-12}{index.Encryption}");
        }
        return 0;
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..(max - 3)] + "...";

    public static async Task<int> ExtractAsync(Dictionary<string, string> options)
    {
        var file = RequireArchive(options);
        var readOptions = ArchiveCommandOptions.BuildReadOptions(options);
        var decoded = !options.ContainsKey("raw");
        var texturesToPng = options.ContainsKey("textures-to-png");
        var filter = options.GetValueOrDefault("filter");
        var outputDir = options.GetValueOrDefault("out")
                        ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!,
                            Path.GetFileNameWithoutExtension(file) + "_extracted");
        if (Directory.Exists(file) && Path.GetRelativePath(file, outputDir) == ".")
        {
            throw new ArgumentException("Choose an output folder different from the source folder.");
        }
        Directory.CreateDirectory(outputDir);

        using var npk = ArchiveFactory.Open(file, readOptions, new WpkOpenOptions
        {
            MergeCounterpart = options.ContainsKey("merge-counterpart"),
            RestorePaths = options.ContainsKey("restore-paths"),
            GameId = options.GetValueOrDefault("game"),
        });
        var exported = 0;
        var failed = 0;
        var encrypted = 0;

        var batch = new BatchExport(ArchiveCommandOptions.Jobs(options), Directory.Exists(file) ? file : null);
        var items = npk.EnumerateEntries().Select((handle, ordinal) => (handle, ordinal))
            .Where(item =>
            {
                var name = item.handle.Info.Filename;
                return Matches(name, filter) || Matches(AudioBank.ResolveWemPath(name, options.GetValueOrDefault("game")), filter);
            }).ToArray();
        await batch.RunAsync(items.Length, npk.CanDecodeConcurrently, i => BatchExport.Estimate(items[i].handle.Info),
            async (i, token) =>
        {
            var (handle, ordinal) = items[i];
            var index = handle.Info;
            try
            {
                // A one-pass export has no consumers of the decoded-entry cache.
                var entry = handle.Decode();
                if (entry.GetLoadError() is { } error)
                {
                    throw new InvalidDataException(error);
                }

                var filename = entry.GetExportFilename(decoded);
                var name = ArchiveExportPath.FromEntryName(decoded
                    ? AudioBank.ResolveWemPath(filename, options.GetValueOrDefault("game"))
                    : filename);
                var target = Path.Combine(outputDir, name);
                await batch.WriteEntryAsync(target, entry, decoded, texturesToPng, i, token);
                if (entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Encrypted))
                {
                    Interlocked.Increment(ref encrypted);
                }
                var done = Interlocked.Increment(ref exported);
                if (done % 100 == 0)
                {
                    Console.WriteLine($"[{done}/{items.Length}] extracted...");
                }
            }
            catch (Exception exc) when (exc is not (OperationCanceledException or OutOfMemoryException))
            {
                Interlocked.Increment(ref failed);
                Console.Error.WriteLine($"entry {ordinal} ({index.Filename}): {exc.Message}");
            }
        }, CancellationToken.None);

        Console.WriteLine($"Done: {exported} extracted, {failed} failed -> {outputDir}");
        if (encrypted > 0)
        {
            Console.WriteLine($"Encrypted payloads preserved: {encrypted}");
        }
        return failed > 0 ? 1 : 0;
    }

    private static string RequireArchive(Dictionary<string, string> options)
    {
        if (options.TryGetValue("game", out var id) &&
            NeoXtractor.Core.Plugins.GamePlugins.Get(id) is IFolderArchiveProvider)
        {
            if (!options.TryGetValue("file", out var path) || !Directory.Exists(path))
            {
                throw new ArgumentException("Select an existing resource folder.");
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }

        return ArchiveCommandOptions.RequireFile(options);
    }

    private static IArchiveReader Open(Dictionary<string, string> options)
    {
        return ArchiveFactory.Open(RequireArchive(options), ArchiveCommandOptions.BuildReadOptions(options), new WpkOpenOptions
        {
            MergeCounterpart = options.ContainsKey("merge-counterpart"),
            RestorePaths = options.ContainsKey("restore-paths"),
            GameId = options.GetValueOrDefault("game"),
        });
    }

    private static bool Matches(string filename, string? filter)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return true;
        }
        // Simple glob: supports '*' and '?' over the whole filename.
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(filter)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(filename, pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

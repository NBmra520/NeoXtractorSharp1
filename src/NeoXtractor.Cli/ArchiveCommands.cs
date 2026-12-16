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
        var filter = options.GetValueOrDefault("filter");
        var outputDir = options.GetValueOrDefault("out")
                        ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)) ?? file,
                            Path.GetFileNameWithoutExtension(file) + "_extracted");
        var settings = new ArchiveExportOptions
        {
            Decoded = !options.ContainsKey("raw"),
            TexturesToPng = options.ContainsKey("textures-to-png"),
            GameId = options.GetValueOrDefault("game"),
            Jobs = ArchiveCommandOptions.Jobs(options)
        };
        using var archive = Open(options);
        var items = archive.EnumerateEntries()
            .Select(handle => new ArchiveExportItem(handle, handle.Info.Filename))
            .Where(item => Matches(item.DisplayName, filter) ||
                Matches(AudioBank.ResolveWemPath(item.DisplayName, settings.GameId), filter))
            .ToArray();
        var result = await ArchiveExport.RunAsync(archive, items, outputDir, settings,
            CancellationToken.None, new ExtractionProgress(items.Length));
        foreach (var failure in result.Failures)
        {
            Console.Error.WriteLine($"entry {failure.Index} ({failure.Filename}): {failure.Message}");
        }
        Console.WriteLine($"Done: {result.Exported} extracted, {result.Failed} failed -> {outputDir}");
        if (result.FilesRenamed > 0 || result.FilesWritten != result.Exported)
        {
            Console.WriteLine($"Files written: {result.FilesWritten}, renamed to avoid conflicts: {result.FilesRenamed}");
        }
        if (result.Encrypted > 0)
        {
            Console.WriteLine($"Encrypted payloads preserved: {result.Encrypted}");
        }
        return result.Failed > 0 ? 1 : 0;
    }

    private sealed class ExtractionProgress(int total) : IProgress<ArchiveExportUpdate>
    {
        public void Report(ArchiveExportUpdate update)
        {
            if (update.Succeeded && update.Exported % 100 == 0)
            {
                Console.WriteLine($"[{update.Exported}/{total}] extracted...");
            }
        }
    }

    private static string RequireArchive(Dictionary<string, string> options)
    {
        if (options.TryGetValue("file", out var path) && Directory.Exists(path))
        {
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

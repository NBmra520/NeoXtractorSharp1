using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Audio.Wwise;

namespace NeoXtractor.Cli;

internal static class AudioCommand
{
    /// <summary>Converts WEM audio or lists and exports tracks from an audio bank.</summary>
    public static async Task<int> RunAsync(Dictionary<string, string> options)
    {
        var file = ArchiveCommandOptions.RequireFile(options);
        var data = File.ReadAllBytes(file);

        var target = options.GetValueOrDefault("target")?.ToLowerInvariant();
        if (AudioBank.IsBank(data) || AudioBank.IsBankExtension(Path.GetExtension(file).TrimStart('.')) ||
            options.ContainsKey("bank"))
        {
            var bank = AudioBank.Open(data, options.GetValueOrDefault("game"), file);
            if (options.ContainsKey("list"))
            {
                foreach (var track in bank.Tracks)
                {
                    Console.WriteLine(track.Name);
                }
                return 0;
            }

            var directory = options.GetValueOrDefault("out") ?? (file + "_bank");
            var batch = new BatchExport(ArchiveCommandOptions.Jobs(options));
            var failed = 0;
            await batch.ExportTracksAsync(bank, directory, target, error =>
            {
                Interlocked.Increment(ref failed);
                Console.Error.WriteLine(error);
            }, CancellationToken.None);
            var exported = bank.Tracks.Count - failed;
            Console.WriteLine($"Done: {exported}/{bank.Tracks.Count} tracks exported -> {directory}");
            return exported == bank.Tracks.Count ? 0 : 1;
        }

        if (target is null)
        {
            target = Wem.Probe(data).Codec switch
            {
                "opus" => "opus",
                "pcm" or "ptadpcm" => "wav",
                _ => "ogg",
            };
        }

        var result = new AudioClip(data, "wem").ConvertTo(target);
        var output = options.GetValueOrDefault("out") ?? Path.ChangeExtension(AudioBank.ResolveWemPath(file, options.GetValueOrDefault("game")), result.Extension);
        await File.WriteAllBytesAsync(output, result.Data);
        Console.WriteLine($"{data.Length} bytes -> {result.Data.Length} bytes -> {output}");
        return 0;
    }
}

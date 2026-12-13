using NeoXtractor.Core;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Cli;

internal static class ArchiveCommandOptions
{
    public static int Jobs(Dictionary<string, string> options)
    {
        if (!int.TryParse(options.GetValueOrDefault("jobs", "0"), out var jobs) ||
            jobs is < 0 or > Core.Archives.BatchExport.MaxJobs)
        {
            throw new ArgumentException("--jobs requires an integer from 0 to 32.");
        }
        return jobs;
    }

    public static NpkReadOptions BuildReadOptions(Dictionary<string, string> options)
    {
        var readOptions = new NpkReadOptions();

        // --game takes the configuration from an installed plugin, so the CLI
        // uses the same keys as the GUI instead of a hand-written config file.
        if (options.TryGetValue("game", out var gameId) && !string.IsNullOrEmpty(gameId))
        {
            if (GamePlugins.Get(gameId) is not { } plugin)
            {
                throw new ArgumentException($"unknown game plugin: {gameId}");
            }
            readOptions = plugin.CreateConfig().CreateNpkReadOptions();
            Log.Info($"Game plugin: {plugin.GameId} ({plugin.DisplayName})");
        }

        if (options.TryGetValue("config", out var configPath))
        {
            var config = GameConfig.FromFile(configPath);
            readOptions = config.CreateNpkReadOptions(readOptions);
        }

        if (options.TryGetValue("xor-key", out var xorKey) && uint.TryParse(xorKey, out var key))
        {
            readOptions = readOptions with { DecryptionKey = key };
        }
        if (options.TryGetValue("info-size", out var infoSize) && int.TryParse(infoSize, out var size))
        {
            readOptions = readOptions with { InfoSize = size };
        }
        return readOptions;
    }

    public static string RequireFile(Dictionary<string, string> options)
    {
        if (!options.TryGetValue("file", out var file) || !File.Exists(file))
        {
            throw new ArgumentException("A valid NPK file path is required.");
        }
        return file;
    }
}

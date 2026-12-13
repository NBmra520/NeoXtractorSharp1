using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var command = args[0];
        var options = ParseOptions(args[1..]);

        // Discover game plugins once so their IDX tables are registered before
        // any package is opened.
        _ = GamePlugins.Installed;

        if (options.TryGetValue("log-level", out var level) && Enum.TryParse<LogLevel>(level, true, out var parsed))
        {
            Log.MinimumLevel = parsed;
        }
        else if (Environment.GetEnvironmentVariable("LOG_LEVEL") is { } envLevel
                 && Enum.TryParse<LogLevel>(envLevel, true, out var envParsed))
        {
            Log.MinimumLevel = envParsed;
        }

        try
        {
            // Game plugins contribute their own commands (index builders and
            // converters), so the CLI stays free of game-specific code.
            if (FindGameCommand(command) is { } gameCommand)
            {
                return gameCommand.Run(options);
            }

            return command switch
            {
                "list" => ArchiveCommands.List(options),
                "extract" => await ArchiveCommands.ExtractAsync(options),
                "image" => ImageCommand.Run(options),
                "audio" => await AudioCommand.RunAsync(options),
                "nbs" => NbsCommand.Run(options),
                "bindict" => BindictCommand.Run(options),
                "mesh" => MeshCommand.Run(options),
                "info" => ArchiveCommands.Info(options),
                "selftest" => SelfTestCommand.Run(options),
                "--version" or "version" => PrintVersion(),
                _ => Unknown(command),
            };
        }
        catch (Exception exc)
        {
            Console.Error.WriteLine($"error: {exc.Message}");
            if (Log.MinimumLevel <= LogLevel.Debug)
            {
                Console.Error.WriteLine(exc);
            }
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            NeoXtractor CLI (.NET 11) - extract resources from NeoX archives

            Usage:
              neoxtractor-cli info     <archive> [--config <json>]
              neoxtractor-cli list     <archive> [--config <json>] [--filter <glob>]
              neoxtractor-cli extract  <archive> [-o <dir>] [--config <json>] [--filter <glob>] [--raw] [--textures-to-png]
              neoxtractor-cli image    <texture|archive> [-o <png>] [--ext <ext>|--entry <id|name>]
              neoxtractor-cli audio    <wem|bnk|fsb> [-o <out>] [--target ogg|opus|wav] [--list]
              neoxtractor-cli nbs      <nbs> [-o <ivf|mkv>] [--to ivf|mkv|info]
              neoxtractor-cli bindict  <pyc> [-o <txt>] [--json]
              neoxtractor-cli mesh     <mesh> [--game <id>] [-o <out>] [--format gltf|obj|smd|ascii|iqe|pmx|fbx] [--info]
              neoxtractor-cli pathindex build <dir> [-o <bin>]
              neoxtractor-cli pathindex tojson <bin> [-o <json>]
              neoxtractor-cli pathindex fromjson <json> [-o <bin>]
              neoxtractor-cli wwiseindex convert <input> [-o <output>]
              neoxtractor-cli wwiseindex info <bin>
              neoxtractor-cli wwiseindex build <events.py|json> [-o <bin>]
              neoxtractor-cli eggyparty-script-paths <android-script.npk|paths.json> [-o <config.json|index.bin>]
              neoxtractor-cli selftest [--vectors <vectors.json>]
              neoxtractor-cli --version

            Options:
              --game <id>         Use the configuration provided by an installed game plugin
              --config <json>     Game config JSON (XOR/AES keys, name map)
              --xor-key <uint>    Override BASIC_XOR decryption key
              --info-size <int>   Override index entry size (28 or 32)
              --filter <glob>     Filter entries by filename (e.g. *.png)
              -o, --out <path>    Output directory for extract / output path for image/audio/nbs
              --ext <ext>         Override texture extension for the image command
              --entry <id|name>   Convert one archive entry instead of a raw texture file
              --textures-to-png   Convert supported textures to PNG during extract (ignored with --raw)
              --jobs <n>          Concurrent extract/audio workers (0 auto, 1 serial, up to 32)
              --target <t>        Force audio target (ogg/opus/wav); default: probe decides
              --list              List embedded bank media instead of extracting
              --raw               Export original source bytes instead of decoded data
              --merge-counterpart Overlay the base/hot-update counterpart IDX (WPK only)
              --restore-paths     Restore original vfs paths from THFB + path_index.bin (WPK only)
              --log-level <level> Debug|Info|Warning|Error|Critical

            Built-in containers: NXPK, EXPK, SKPW IDX + WPK, standalone FKPW WPK
            Installed game plugins can open additional formats.
            """);
    }

    private static int PrintVersion()
    {
        Console.WriteLine($"NeoXtractor {BuildInfo.Version ?? "development"} (Build: {BuildInfo.ShortCommitHash})");
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintUsage();
        return 2;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var key = arg[2..];
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    options[key] = args[++i];
                }
                else
                {
                    options[key] = "true";
                }
            }
            else if (arg is "-o" or "-O")
            {
                options["out"] = i + 1 < args.Length ? args[++i] : string.Empty;
            }
            else
            {
                positional.Add(arg);
            }
        }

        if (positional.Count > 0)
        {
            options["file"] = positional[0];
        }
        for (var i = 1; i < positional.Count; i++)
        {
            options[$"arg{i}"] = positional[i];
        }
        return options;
    }

    private static IGameCommand? FindGameCommand(string name) =>
        GamePlugins.Installed
            .SelectMany(plugin => plugin.Commands)
            .FirstOrDefault(command => string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase));
}

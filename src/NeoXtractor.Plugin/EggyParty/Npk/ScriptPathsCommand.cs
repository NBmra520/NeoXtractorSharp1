using System.Text.Json;
using System.Text.Json.Serialization;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mapping.Nxtr;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.Python;

namespace NeoXtractor.Plugin.EggyParty.Npk;

/// <summary>Builds a signature map from the original paths in companion bytecode.</summary>
internal sealed class ScriptPathsCommand : IGameCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    public string Name => "eggyparty-script-paths";
    public string Usage => "eggyparty-script-paths <android-script.npk|paths.json> [-o <config.json|index.bin>]";

    public int Run(IReadOnlyDictionary<string, string> options)
    {
        if (options.ContainsKey("help"))
        {
            Console.WriteLine(Usage);
            return 0;
        }
        if (options.GetValueOrDefault("file") is not { Length: > 0 } input)
        {
            throw new ArgumentException($"Usage: {Usage}");
        }

        var output = Path.GetFullPath(options.GetValueOrDefault("out") ?? Path.ChangeExtension(input, ".paths.json"));
        var binary = Path.GetExtension(output).Equals(".bin", StringComparison.OrdinalIgnoreCase);
        if (!binary && !Path.GetExtension(output).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The output path must end in .json or .bin.");
        }

        if (Path.GetExtension(input).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (!binary)
            {
                throw new ArgumentException("Choose a .bin output when converting a script path list.");
            }
            var config = GameConfig.FromFile(input);
            if (config.EntryPathList is not { GameId: EggyPartyPlugin.Id } pathList
                || config.EntrySignatureNameMap.Count != 0)
            {
                throw new ArgumentException("The input must be an EggyParty config with only an entry_path_list.");
            }
            return WriteBinary(pathList.Paths, output);
        }

        using var archive = ArchiveFactory.Open(input);
        if (archive is not NpkFile)
        {
            throw new InvalidDataException("Script path recovery requires an NPK archive.");
        }
        var paths = new Dictionary<ulong, string>();
        var ambiguous = new HashSet<ulong>();
        var unreadable = 0;
        for (var i = 0; i < archive.FileCount; i++)
        {
            ArchiveEntry entry;
            try
            {
                entry = archive.GetEntryHandle(i).Decode();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                unreadable++;
                continue;
            }

            if ((entry.DataFlags & (ArchiveEntryDataFlags.Encrypted | ArchiveEntryDataFlags.Error)) != 0)
            {
                unreadable++;
                continue;
            }
            var path = GetModulePath(MarshalCodeReader.ReadFilename(entry.GetExportData(decoded: false)));
            if (path is null)
            {
                continue;
            }
            var signature = entry.FileSignature;
            if (!paths.TryAdd(signature, path) && !string.Equals(paths[signature], path, StringComparison.Ordinal))
            {
                ambiguous.Add(signature);
            }
        }

        foreach (var signature in ambiguous)
        {
            paths.Remove(signature);
        }
        if (paths.Count == 0)
        {
            throw new InvalidDataException($"No script paths found in '{input}'. Use the corresponding Android script archive.");
        }

        var hashedPaths = new List<string>(paths.Count);
        var overrides = new Dictionary<string, string>();
        foreach (var (signature, path) in paths)
        {
            if (ScriptPathIndex.GetSignature(path) == signature)
            {
                hashedPaths.Add(path);
            }
            else
            {
                overrides.Add($"0x{signature:x}", path);
            }
        }
        if (binary)
        {
            if (overrides.Count > 0)
            {
                throw new InvalidDataException($"Found {overrides.Count} nonmatching signatures. Use JSON to preserve them.");
            }
            return WriteBinary(hashedPaths, output);
        }

        hashedPaths.Sort(StringComparer.Ordinal);
        using var stream = File.Create(output);
        JsonSerializer.Serialize(stream, new
        {
            Name = $"EggyParty Scripts ({Path.GetFileNameWithoutExtension(input)})",
            EntryPathList = new NpkEntryPathList(EggyPartyPlugin.Id, hashedPaths),
            EntrySignatureNameMap = overrides.Count > 0 ? overrides : null,
        }, JsonOptions);
        Console.WriteLine($"Recovered {paths.Count} paths from {archive.FileCount} entries " +
                          $"({overrides.Count} explicit signatures, {unreadable} unreadable or encrypted, " +
                          $"{ambiguous.Count} ambiguous signatures) -> {output}");
        return 0;
    }

    private static int WriteBinary(IReadOnlyList<string> paths, string output)
    {
        var index = ScriptPathIndex.Build(paths);
        if (index.Count == 0 || index.Count != paths.Distinct(StringComparer.Ordinal).Count())
        {
            throw new InvalidDataException("An embedded script index requires nonempty, unambiguous paths.");
        }

        var ordered = index.Values.Order(StringComparer.Ordinal).ToArray();
        var data = NxtrPathIndexBuilder.BuildIndex(ordered, buildTime: 0);
        File.WriteAllBytes(output, data);
        Console.WriteLine($"Wrote {ordered.Length} script paths ({data.Length} bytes) -> {output}");
        return 0;
    }

    private static string? GetModulePath(string? source)
    {
        if (source is null || !source.EndsWith(".py", StringComparison.Ordinal))
        {
            return null;
        }

        var path = source[..^3].Replace('\\', '/');
        return ScriptPathIndex.IsModulePath(path) ? path : null;
    }
}

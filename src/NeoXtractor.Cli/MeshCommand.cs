using System.Text.Json;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Mesh.Formats;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Cli;

/// <summary>CLI entry point for mesh parsing and conversion.</summary>
internal static class MeshCommand
{
    public static int Run(Dictionary<string, string> options)
    {
        if (!options.TryGetValue("file", out var file) || string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("input mesh file path is required");
        }

        if (!File.Exists(file))
        {
            throw new ArgumentException($"input mesh file not found: {file}");
        }

        var mesh = CreateLoader(options.GetValueOrDefault("game")).LoadFromBytes(File.ReadAllBytes(file));
        if (mesh is null)
        {
            Console.Error.WriteLine($"error: failed to parse mesh file: {file}");
            return 1;
        }

        var wantsInfo = options.ContainsKey("info");
        var wantsConversion = options.TryGetValue("format", out var format);
        if (!wantsInfo && !wantsConversion)
        {
            wantsInfo = true;
        }

        if (wantsInfo)
        {
            PrintInfo(mesh);
        }

        if (wantsConversion)
        {
            if (string.IsNullOrWhiteSpace(format) || format == "true")
            {
                format = "gltf";
            }

            var spec = MeshConverter.Find(format)
                ?? throw new ArgumentException($"unknown mesh format: {format}");

            var output = options.GetValueOrDefault("out");
            if (string.IsNullOrWhiteSpace(output))
            {
                output = Path.ChangeExtension(file, spec.Extension);
            }
            else if (Directory.Exists(output))
            {
                output = Path.Combine(output, Path.GetFileName(Path.ChangeExtension(file, spec.Extension)));
            }

            var bytes = spec.Writer(mesh);
            File.WriteAllBytes(output, bytes);
            Console.WriteLine($"Wrote {output} ({bytes.Length} bytes, format={spec.Key})");
        }

        return 0;
    }

    public static void RunVectors(string testsDirectory, Action<string, string, string> check)
    {
        var path = Path.Combine(testsDirectory, "mesh_vectors.json");
        if (!File.Exists(path))
        {
            return;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("cases", out var cases))
        {
            return;
        }

        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var expected = item.GetProperty("expected").GetString()!;
            try
            {
                var kind = item.GetProperty("kind").GetString()!;
                var input = Convert.FromHexString(item.GetProperty("input").GetString()!);
                var gameId = item.TryGetProperty("game_id", out var game) ? game.GetString() : null;
                var actual = kind switch
                {
                    "parse" => ParseActual(CreateLoader(gameId), input),
                    "convert" => ConvertActual(CreateLoader(gameId), input, item.GetProperty("format").GetString()!),
                    "layout" => RunPluginLayout(item),
                    _ => throw new ArgumentException($"unknown vector kind: {kind}"),
                };
                check(name, expected, actual);
            }
            catch (Exception exception)
            {
                check(name, expected, $"EXCEPTION: {exception.Message}");
            }
        }
    }

    private static MeshLoader CreateLoader(string? gameId)
    {
        if (gameId is null)
        {
            return new MeshLoader();
        }

        var plugin = GamePlugins.Get(gameId)
            ?? throw new ArgumentException($"unknown game plugin: {gameId}");
        return new MeshLoader(plugin.GetCapability<IMeshParser>());
    }

    private static string ParseActual(MeshLoader loader, byte[] input)
    {
        var mesh = loader.LoadFromBytes(input);
        return mesh is null ? "null" : MeshCanonicalJson.Serialize(mesh);
    }

    private static string ConvertActual(MeshLoader loader, byte[] input, string format)
    {
        var mesh = loader.LoadFromBytes(input)
            ?? throw new InvalidOperationException("mesh parsing failed");
        return Convert.ToHexString(MeshConverter.Convert(mesh, format)).ToLowerInvariant();
    }

    private static string RunPluginLayout(JsonElement item)
    {
        foreach (var selfTest in GamePlugins.Capabilities<IGameSelfTest>())
        {
            if (selfTest.TryRun("layout", item, out var result))
            {
                return result;
            }
        }
        throw new InvalidDataException("No installed plugin handled the mesh layout vector.");
    }

    private static void PrintInfo(MeshData mesh)
    {
        Console.WriteLine($"version: {mesh.Version}");
        Console.WriteLine($"type: {mesh.Type}");
        Console.WriteLine($"vertices: {mesh.VertexCount}");
        Console.WriteLine($"faces: {mesh.FaceCount}");
        Console.WriteLine($"uvs: {mesh.UvCount}");
        Console.WriteLine($"bones: {mesh.Bones.Count}");

        if (mesh.Mesh.Position.Count == 0)
        {
            Console.WriteLine("bounds: (empty)");
            return;
        }

        var minX = mesh.Mesh.Position.Min(p => p[0]);
        var minY = mesh.Mesh.Position.Min(p => p[1]);
        var minZ = mesh.Mesh.Position.Min(p => p[2]);
        var maxX = mesh.Mesh.Position.Max(p => p[0]);
        var maxY = mesh.Mesh.Position.Max(p => p[1]);
        var maxZ = mesh.Mesh.Position.Max(p => p[2]);
        Console.WriteLine(
            $"bounds: ({PyFloat.Repr(minX)}, {PyFloat.Repr(minY)}, {PyFloat.Repr(minZ)}) - " +
            $"({PyFloat.Repr(maxX)}, {PyFloat.Repr(maxY)}, {PyFloat.Repr(maxZ)})");
    }
}

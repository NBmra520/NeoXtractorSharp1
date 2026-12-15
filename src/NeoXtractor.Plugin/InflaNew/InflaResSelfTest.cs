using System.Buffers.Binary;
using System.Text.Json;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.InflaNew;

/// <summary>
/// Synthetic loose-cipher checks. Packed .nxz fixtures are not committed; those are compared outside the tree.
/// </summary>
internal sealed class InflaResSelfTest : IGameSelfTest
{
    public string VectorsFileName => "infla_res_vectors.json";

    public void RunSharedVectors(JsonElement root, Action<string, string, string> check)
    {
        _ = root;
        CheckRoundTrip(check);
        CheckArchive(check);
    }

    public bool TryRun(string kind, JsonElement entry, out string actual)
    {
        _ = kind;
        _ = entry;
        actual = string.Empty;
        return false;
    }

    private static void CheckRoundTrip(Action<string, string, string> check)
    {
        var samples = new (string Name, byte[] Plain)[]
        {
            ("words", "cfg_activity_version#name#1\n"u8.ToArray()),
            ("tail", "hash_data\nfile\n"u8.ToArray()),
            ("hlsl", "// post\r\nfloat4 main(){return 0;}\r\n"u8.ToArray()),
            ("nfx", "#ifndef TRUE\r\n#define TRUE 1\r\n#endif\r\n"u8.ToArray()),
            ("json", "{\"name\":\"value\"}\n"u8.ToArray()),
            ("utf8-boundary", "abcdef后\n"u8.ToArray()),
            ("nxsc", BuildNxsc()),
            ("csb", BuildCsb()),
        };

        foreach (var (name, plain) in samples)
        {
            var encoded = Encode(plain);
            var decoded = G86LooseCipher.Decode(encoded);
            check($"infla_res.cipher({name})", Convert.ToHexString(plain), Convert.ToHexString(decoded));
            check($"infla_res.needs_decode({name})", "True", G86LooseFile.NeedsDecode(encoded).ToString());
            check($"infla_res.plain_stays({name})", "False", G86LooseFile.NeedsDecode(plain).ToString());
        }
    }

    private static void CheckArchive(Action<string, string, string> check)
    {
        var root = Directory.CreateTempSubdirectory("infla-res-");
        try
        {
            var plain = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["filelist.txt"] = "hash_data\nfoo.nxs\n"u8.ToArray(),
                ["log.txt"] = "2024-01-01 00:00:00 info hello world\n"u8.ToArray(),
                ["plain.json"] = "{\"ok\":true}\n"u8.ToArray(),
                ["clip.mp4"] = BuildMp4(),
                ["icon.png"] = BuildPng(),
                ["cache.nxsc"] = BuildNxsc(),
                ["noise.bin"] = BuildNoise(),
            };
            var encoded = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["table.txt"] = Encode("cfg_activity_version#name#1\n"u8.ToArray()),
                ["post.hlsl"] = Encode("// post\r\nfloat4 main(){return 0;}\r\n"u8.ToArray()),
                ["effect.nfx"] = Encode("#ifndef TRUE\r\n#define TRUE 1\r\n#endif\r\n"u8.ToArray()),
                ["ui.csb"] = Encode(BuildCsb()),
                ["compiled.nxsc"] = Encode(BuildNxsc()),
                ["pack.json"] = Encode("{\"name\":\"value\"}\n"u8.ToArray()),
            };

            foreach (var (name, bytes) in plain.Concat(encoded))
            {
                File.WriteAllBytes(Path.Combine(root.FullName, name), bytes);
            }

            using var archive = new InflaResArchive(root.FullName);
            var entries = new Dictionary<string, NeoXtractor.Core.Archives.ArchiveEntry>(StringComparer.Ordinal);
            for (var i = 0; i < archive.FileCount; i++)
            {
                var entry = archive.DecodeEntry(i);
                entries[entry.Filename] = entry;
            }

            foreach (var (name, bytes) in plain)
            {
                var entry = entries[name];
                check($"infla_res.keep({name})", Convert.ToHexString(bytes), Convert.ToHexString(entry.Data));
                check($"infla_res.keep_name({name})", name, entry.GetExportFilename(true));
                check($"infla_res.keep_layers({name})", "", string.Join(',', entry.UnwrapLayers));
            }

            CheckDecoded(check, entries, "table.txt", "cfg_activity_version#name#1\n"u8.ToArray(), "table.txt");
            CheckDecoded(check, entries, "post.hlsl", "// post\r\nfloat4 main(){return 0;}\r\n"u8.ToArray(), "post.hlsl");
            CheckDecoded(check, entries, "effect.nfx", "#ifndef TRUE\r\n#define TRUE 1\r\n#endif\r\n"u8.ToArray(), "effect.nfx");
            CheckDecoded(check, entries, "ui.csb", BuildCsb(), "ui.csb");
            CheckDecoded(check, entries, "compiled.nxsc", BuildNxsc(), "compiled.nxsc");
            CheckDecoded(check, entries, "pack.json", "{\"name\":\"value\"}\n"u8.ToArray(), "pack.json");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void CheckDecoded(
        Action<string, string, string> check,
        Dictionary<string, NeoXtractor.Core.Archives.ArchiveEntry> entries,
        string name,
        byte[] plain,
        string exportName)
    {
        var entry = entries[name];
        check($"infla_res.decode({name})", Convert.ToHexString(plain), Convert.ToHexString(entry.Data));
        check($"infla_res.decode_name({name})", exportName, entry.GetExportFilename(true));
        check($"infla_res.decode_layers({name})", "G86", string.Join(',', entry.UnwrapLayers));
    }

    private static byte[] BuildNxsc()
    {
        var text = "NXSC\u0001shader cache sample line\n"u8.ToArray();
        return text;
    }

    private static byte[] BuildCsb()
    {
        var data = new byte[32];
        data[0] = 0x38;
        data[4] = 0x34;
        data[6] = 0x64;
        for (var i = 8; i < data.Length; i++)
        {
            data[i] = 0x11;
        }
        return data;
    }

    private static byte[] BuildMp4()
    {
        var data = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(data, 24);
        "ftyp"u8.CopyTo(data.AsSpan(4));
        "isom"u8.CopyTo(data.AsSpan(8));
        return data;
    }

    private static byte[] BuildPng()
    {
        var data = new byte[24];
        data[0] = 0x89;
        "PNG"u8.CopyTo(data.AsSpan(1));
        data[4] = 0x0D;
        data[5] = 0x0A;
        data[6] = 0x1A;
        data[7] = 0x0A;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), 13);
        "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), 1);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20), 1);
        return data;
    }

    private static byte[] BuildNoise()
    {
        var data = new byte[64];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(0xA5 ^ i);
        }
        return data;
    }

    private static byte[] Encode(ReadOnlySpan<byte> plain)
    {
        var output = plain.ToArray();
        var words = plain.Length / 4;
        var key = 0x18b7a467u;
        for (var i = 0; i < words; i++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(plain.Slice(i * 4, 4));
            var cipher = RotateRight(~value ^ key, i & 31);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), cipher);
            key = value;
        }

        for (var j = 0; j < plain.Length % 4; j++)
        {
            var rotated = (byte)(plain[words * 4 + j] ^ (byte)~(key >> (8 * j)));
            var cipher = j == 0 ? rotated : (byte)(((rotated >> j) | (rotated << (8 - j))) & 0xFF);
            output[words * 4 + j] = cipher;
        }

        return output;
    }

    private static uint RotateRight(uint value, int count) =>
        count == 0 ? value : (value >> count) | (value << (32 - count));
}

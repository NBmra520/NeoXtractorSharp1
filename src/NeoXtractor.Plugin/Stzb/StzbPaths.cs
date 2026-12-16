using System.Text;
using NeoXtractor.Core.Hashing;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Plugin.Stzb;

internal static class StzbPaths
{
    private const string Manifest = "_all_res_file.bin";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static IReadOnlyDictionary<uint, string> Load(string archive)
    {
        var directory = Path.GetDirectoryName(archive) ?? string.Empty;
        var path = Path.Combine(directory, "res", Manifest);
        if (!File.Exists(path))
        {
            path = Path.Combine(directory, Manifest);
        }
        if (!File.Exists(path))
        {
            return new Dictionary<uint, string>();
        }

        using var stream = SharedFile.OpenRead(path);
        return Read(stream);
    }

    private static IReadOnlyDictionary<uint, string> Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Utf8, leaveOpen: true);
        var count = reader.ReadUInt32();
        if (count > 1_000_000)
        {
            throw new InvalidDataException("STZB manifest entry limit exceeded.");
        }

        var paths = new Dictionary<uint, string>((int)count);
        var ambiguous = new HashSet<uint>();
        var bytes = new byte[4096];
        long total = 4;
        for (var i = 0; i < count; i++)
        {
            _ = reader.ReadByte();
            var length = reader.ReadUInt16();
            total += 3 + length;
            if (length > bytes.Length || total > 64 * 1024 * 1024)
            {
                throw new InvalidDataException("STZB manifest exceeds the supported size.");
            }
            var value = bytes.AsSpan(0, length);
            stream.ReadExactly(value);
            if (!value.StartsWith("res/"u8))
            {
                continue;
            }

            var path = Utf8.GetString(value[4..]);
            if (path.Contains(':') || path.Contains('\\') || path.Any(char.IsControl) ||
                path.Split('/').Any(segment => segment is "" or "." or ".."))
            {
                throw new InvalidDataException("Invalid STZB resource path.");
            }

            Add(path, path);
            if (Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".dds" or ".tga")
            {
                Add(Path.ChangeExtension(path, ".astc"), Path.ChangeExtension(path, ".ktx"));
            }
        }

        foreach (var hash in ambiguous)
        {
            paths.Remove(hash);
        }
        return paths;

        void Add(string key, string output)
        {
            var hash = MurmurHash3.Hash32(Utf8.GetBytes(key.Replace('/', '\\')), 0x9747B28C);
            if (!paths.TryAdd(hash, output) && paths[hash] != output)
            {
                ambiguous.Add(hash);
            }
        }
    }
}

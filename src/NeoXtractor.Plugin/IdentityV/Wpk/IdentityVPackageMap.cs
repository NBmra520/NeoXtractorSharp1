using System.Text.Json;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Plugin.IdentityV.Wpk;

/// <summary>Maps logical resource prefixes to local IDX stems. No archive is mounted here.</summary>
internal sealed class IdentityVPackageMap
{
    private readonly HashSet<string> _stems = new(StringComparer.Ordinal)
    {
        "chr_player", "chr_boss", "chr_prop", "chr_painter", "chr_common", "chr_guajian",
        "chr_guanjia", "chr_creature", "chr_dual_prop", "fx", "shader", "scene", "ui",
        "common", "lut", "material", "sockets", "wwise", "section", "vat", "model_effect"
    };
    private readonly Dictionary<string, string> _rules = new(StringComparer.Ordinal);
    private int _depth = 1;
    private string? _defaultPackage;

    public IdentityVPackageMap(string archivePath, bool merge)
    {
        foreach (var stem in _stems)
            if (stem.StartsWith("chr_", StringComparison.Ordinal))
                _rules["chr/" + stem[4..]] = stem;

        var directory = Path.GetDirectoryName(archivePath)!;
        var parent = Directory.GetParent(directory);
        if (parent is null || !Path.GetFileName(directory).Equals("res", StringComparison.OrdinalIgnoreCase))
            return;
        var hot = parent.Name.Equals("Documents", StringComparison.OrdinalIgnoreCase);
        var root = hot ? parent.Parent : parent;
        if (root is null) return;
        Load(Path.Combine(root.FullName, "pkgmapping.json"));
        if (hot || merge)
            Load(Path.Combine(root.FullName, "Documents", "pkgmapping.json"));
    }

    private static bool SafeStem(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private void Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return;
            using var input = SharedFile.OpenRead(file);
            if (input.Length > 1024 * 1024) return;
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("mapping", out var mappings) || mappings.ValueKind != JsonValueKind.Array) return;
            if (root.TryGetProperty("default_depth", out var depth) && depth.ValueKind == JsonValueKind.Number &&
                depth.TryGetInt32(out var n) && n is >= 1 and <= 8) _depth = n;
            if (root.TryGetProperty("default_pkgname", out var name) && name.ValueKind == JsonValueKind.String &&
                SafeStem(name.GetString())) _defaultPackage = name.GetString();
            foreach (var pair in mappings.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 ||
                    pair[0].ValueKind != JsonValueKind.String || pair[1].ValueKind != JsonValueKind.String) continue;
                var prefix = pair[0].GetString()!;
                var stem = pair[1].GetString()!;
                if (!SafeStem(stem) || prefix.Length > 512 || !prefix.Split('/').All(SafeStem)) continue;
                _rules[prefix] = stem;
                _stems.Add(stem);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"Cannot read package mapping {file}: {ex.Message}");
        }
    }

    public (string? Bucket, string Relative) Resolve(string path)
    {
        var first = path.IndexOf('/');
        if (first <= 0) return (first < 0 ? _defaultPackage : null, path);
        var prefix = path[..first];
        var cut = first;
        string? match = null;
        var offset = 0;
        for (var i = 1; cut > 0 && cut <= 512; i++)
        {
            if (_rules.TryGetValue(path[..cut], out var stem))
            {
                match = stem;
                offset = cut + 1;
            }
            else if (i == _depth && match is null)
            {
                var candidate = path[..cut].Replace('/', '_');
                if (_stems.Contains(candidate))
                {
                    match = candidate;
                    offset = cut + 1;
                }
            }
            cut = path.IndexOf('/', cut + 1);
        }
        if (match is not null) return (match, path[offset..]);
        return _stems.Contains(prefix) ? (prefix, path[(first + 1)..]) : (null, path);
    }
}

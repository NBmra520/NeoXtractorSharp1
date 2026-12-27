using System.Xml;
using NeoXtractor.Core.Animation;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Hashing;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Python;
using NeoXtractor.Plugin.IdentityV.Id5Mapping;

namespace NeoXtractor.Plugin.IdentityV.Skins;

internal static class IdentityVAnimationAudio
{
    internal static IReadOnlyDictionary<AnimationAudioKey, string> Bind(IArchiveReader archive,
        string animationPath, string? modelPath, IReadOnlyList<AnimationAudioKey> keys, CancellationToken token)
    {
        var bindings = new Dictionary<AnimationAudioKey, string>();
        foreach (var key in keys)
        {
            if (key.Name?.Contains("Event|", StringComparison.OrdinalIgnoreCase) == true)
                bindings[key] = IdentityVWwiseIndex.NormalizeEventName(key.Name);
        }

        foreach (var path in Models(animationPath, modelPath).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (keys.All(key => bindings.ContainsKey(key) || string.IsNullOrEmpty(key.Socket))) break;
            try
            {
                if (archive.ReadResource(path, token) is not { } data) continue;
                var sockets = IdentityVSkinResources.Parse(data).Descendants("Object")
                    .Where(obj => obj.Parent?.Name.LocalName.StartsWith("Socket", StringComparison.Ordinal) == true &&
                        ((string?)obj.Attribute("Uri"))?.Contains("/Event|", StringComparison.OrdinalIgnoreCase) == true)
                    .ToLookup(obj => (string?)obj.Parent!.Attribute("Name"), StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    if (bindings.ContainsKey(key) || string.IsNullOrEmpty(key.Socket)) continue;
                    var objects = sockets[key.Socket];
                    var byId = string.IsNullOrEmpty(key.ObjectId) ? [] : objects
                        .Where(obj => string.Equals((string?)obj.Attribute("Id"), key.ObjectId, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    // Shared animations can reference different object IDs on each skin.
                    var candidates = byId.Length != 0 ? byId :
                        objects.Where(obj => !string.IsNullOrEmpty(key.Name) && (string?)obj.Attribute("Name") == key.Name);
                    var matches = candidates
                        .Select(obj => IdentityVWwiseIndex.NormalizeEventName(obj.Attribute("Uri")!.Value))
                        .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                    if (matches.Length == 1) bindings.Add(key, matches[0]);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException)
            {
                Log.Warning($"Cannot read animation audio sockets from {path}: {ex.Message}");
            }
        }
        return bindings;
    }

    internal static AudioEventSwitch? ReadRoleSwitch(IArchiveReader archive, string animationPath,
        string? modelPath, CancellationToken token)
    {
        var model = IdentityVSkinResources.Normalize(modelPath) ?? IdentityVSkinResources.Normalize(animationPath);
        if (model is null || !model.StartsWith("chr/player/", StringComparison.OrdinalIgnoreCase)) return null;
        AudioEventSwitch? result = null;
        var longest = 0;
        void Match(string key, object? pair)
        {
            if (pair is not IReadOnlyList<object?> { Count: 2 } values ||
                values[0] is not string group || values[1] is not string value ||
                IdentityVSkinResources.Normalize(key) is not { } prefix || prefix.Length <= longest ||
                !(model.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                  model.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))) return;
            result = new AudioEventSwitch(Fnv.Hash1(group), Fnv.Hash1(value));
            longest = prefix.Length;
        }
        try
        {
            if (archive.ReadResource("script/pydata/role_switch.nxs", token) is not { Length: > 0 and <= 131072 } data)
                return null;
            var constants = MarshalCodeReader.ReadModuleConstants(data, "pydata/role_switch.py");
            // The module stores path/value pairs individually and as a final constant-key map.
            for (var i = 0; i < constants.Count; i++)
            {
                if (constants[i] is string path && i + 1 < constants.Count) Match(path, constants[i + 1]);
                else if (constants[i] is IReadOnlyList<object?> paths && paths.Count <= i &&
                         paths.All(p => p is string s && s.StartsWith("chr", StringComparison.Ordinal)))
                    for (var j = 0; j < paths.Count; j++)
                        Match((string)paths[j]!, constants[i - paths.Count + j]);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            Log.Warning($"Cannot read voice switches: {ex.Message}");
        }
        return result;
    }

    private static IEnumerable<string> Models(string animationPath, string? modelPath)
    {
        if (IdentityVSkinResources.Normalize(modelPath) is { } selected) yield return selected;
        if (IdentityVSkinResources.Normalize(animationPath) is not { } path) yield break;
        var parts = path.Split('/');
        if (parts.Length < 5 || parts[0] != "chr" || parts[1] is not ("player" or "boss")) yield break;
        for (var i = Math.Min(parts.Length - 3, 6); i >= 2; i--)
        {
            if (parts[i] == "separate_dir") continue;
            yield return string.Join('/', parts, 0, i + 1) + "/" + parts[i] + ".gim";
        }
    }
}

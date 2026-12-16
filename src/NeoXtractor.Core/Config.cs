using System.Text.Json;
using System.Text.Json.Serialization;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core;

/// <summary>
/// Represents a game config (core/config.py): XOR/AES keys, entry name map and
/// Identity V specific switches.
/// </summary>
public sealed record GameConfig
{
    public string Name { get; set; } = "Default";

    /// <summary>Plugin id that produced this config (for example <c>identity_v</c>).</summary>
    [JsonPropertyName("game_id")]
    public string? GameId { get; set; }

    [JsonPropertyName("read_options")]
    public Npk.NpkReadOptions? ReadOptions { get; set; }

    [JsonPropertyName("entry_signature_name_map")]
    public Dictionary<string, string> EntrySignatureNameMap { get; set; } = [];

    [JsonPropertyName("entry_path_list")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Npk.NpkEntryPathList? EntryPathList { get; set; }

    // Identity V special: merge base/hot IDX, expand banks, and label media
    // with Wwise event names.
    [JsonPropertyName("wwise_event_map")]
    public bool WwiseEventMap { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Includes configured entry paths when opening an NPK.</summary>
    public Npk.NpkReadOptions CreateNpkReadOptions(Npk.NpkReadOptions? fallback = null)
    {
        var options = ReadOptions ?? fallback ?? new Npk.NpkReadOptions();
        var explicitPaths = EntrySignatureNameMap.Count > 0
            ? EntrySignatureNameMap
            : ReadOptions?.EntryPaths ?? fallback?.EntryPaths;
        if (EntryPathList is null)
        {
            return options with { EntryPaths = explicitPaths };
        }

        var plugin = GamePlugins.Get(EntryPathList.GameId);
        var index = plugin?.GetCapability<Npk.INpkExtension>()?.BuildEntryPathIndex(EntryPathList.Paths)
            ?? throw new InvalidDataException($"Game plugin '{EntryPathList.GameId}' cannot index NPK paths.");
        if (explicitPaths is null || explicitPaths.Count == 0)
        {
            return options with { EntryPaths = index, IndexedEntryPaths = index };
        }

        var merged = new Dictionary<string, string>(index, StringComparer.Ordinal);
        foreach (var (signature, path) in explicitPaths)
        {
            merged[signature] = path;
        }
        return options with { EntryPaths = merged, IndexedEntryPaths = index };
    }

    /// <summary>Creates a config from file.</summary>
    public static GameConfig FromFile(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return FromJsonElement(document.RootElement);
    }

    public static GameConfig FromJsonElement(JsonElement element)
    {
        var config = new GameConfig();
        if (element.TryGetProperty("name", out var name))
        {
            config.Name = name.GetString() ?? "Default";
        }
        if (element.TryGetProperty("read_options", out var readOptions) && readOptions.ValueKind == JsonValueKind.Object)
        {
            config.ReadOptions = new Npk.NpkReadOptions();
            if (readOptions.TryGetProperty("decryption_key", out var key) && key.ValueKind == JsonValueKind.Number)
            {
                if (key.TryGetUInt32(out var unsignedKey))
                {
                    config.ReadOptions = config.ReadOptions with { DecryptionKey = unsignedKey };
                }
                else if (key.TryGetInt32(out var signedKey))
                {
                    config.ReadOptions = config.ReadOptions with { DecryptionKey = unchecked((uint)signedKey) };
                }
            }
            if (readOptions.TryGetProperty("info_size", out var infoSize) && infoSize.ValueKind == JsonValueKind.Number)
            {
                config.ReadOptions = config.ReadOptions with { InfoSize = infoSize.GetInt32() };
            }
            if (readOptions.TryGetProperty("aes_key", out var aes) && aes.ValueKind == JsonValueKind.String)
            {
                var hex = aes.GetString();
                if (!string.IsNullOrEmpty(hex))
                {
                    config.ReadOptions = config.ReadOptions with { AesKey = Convert.FromHexString(hex.Trim()) };
                }
            }
        }
        if (element.TryGetProperty("entry_signature_name_map", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in map.EnumerateObject())
            {
                config.EntrySignatureNameMap[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }
        }
        if (element.TryGetProperty("entry_path_list", out var list))
        {
            config.EntryPathList = list.Deserialize<Npk.NpkEntryPathList>();
            if (config.EntryPathList is { } pathList && (string.IsNullOrWhiteSpace(pathList.GameId) || pathList.Paths is null))
            {
                throw new JsonException("An NPK path list requires game_id and paths.");
            }
        }
        if (element.TryGetProperty("wwise_event_map", out var wwise) && wwise.ValueKind == JsonValueKind.True)
        {
            config.WwiseEventMap = true;
        }
        return config;
    }
}

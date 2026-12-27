using System.Text.Json;

namespace NeoXtractor.Core.Animation;

public readonly record struct AnimationAudioKey(string? Socket, string? ObjectId, string? Name)
{
    public override string ToString() => string.IsNullOrEmpty(Socket) ? Name ?? ObjectId ?? "" : $"{Socket} / {Name ?? ObjectId}";
}

public sealed record AnimationCue(double Time, string Track, string Event, string? ActionType, string? Resource)
{
    public string? SocketName { get; init; }
    public string? ObjectId { get; init; }
    public bool AllowAudioOverlap { get; init; }
    public bool IsAudio => string.Equals(ActionType, "Audio3D", StringComparison.OrdinalIgnoreCase);
    public AnimationAudioKey AudioKey => new(SocketName, ObjectId, Resource);
}

public sealed record AnimationDescription(string Name, IReadOnlyList<string> Dependencies, IReadOnlyList<string> TrackTypes,
    double StartTime, double EndTime, double DefaultRate, bool Loop, IReadOnlyList<AnimationCue> Cues)
{
    public double Duration => EndTime - StartTime;

    public static AnimationDescription Parse(byte[] data, string fallback)
    {
        if (data.Length > 16 * 1024 * 1024) throw new InvalidDataException("Animation descriptor is too large.");
        if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) data = data[3..];
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected an animation descriptor object.");
        var name = Text(root, "name") ?? fallback;
        var dependencies = new List<string>();
        if (root.TryGetProperty("_FileHeader", out var header) && header.ValueKind == JsonValueKind.Object &&
            (header.TryGetProperty("Dependices", out var list) || header.TryGetProperty("Dependencies", out list)) &&
            list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } path) dependencies.Add(path);
        var trackTypes = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("_FileTypeInfo", out var types) && types.ValueKind == JsonValueKind.Object)
            foreach (var item in types.EnumerateObject())
                if (Text(item.Value, "wrapped_type_name") is { } value) trackTypes.Add(value);

        if (!root.TryGetProperty("animation_property", out var property) || property.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Animation timing metadata is missing.");
        var start = Number(property, "start_time");
        var end = Number(property, "end_time");
        var rate = Number(property, "default_rate", 1);
        if (start < 0 || end < start || end - start > 86400 || rate <= 0 || rate > 100)
            throw new InvalidDataException("Invalid animation timing.");
        var loop = property.TryGetProperty("default_loop", out var repeat) && repeat.ValueKind == JsonValueKind.True;

        var actions = new Dictionary<string, List<(string? Type, AnimationAudioKey Target, bool Overlap)>>(StringComparer.Ordinal);
        foreach (var action in Array(root, "action_data_list"))
            foreach (var item in Array(action, "events"))
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } key)
                {
                    if (!actions.TryGetValue(key, out var matches)) actions[key] = matches = [];
                    matches.Add((Text(action, "type"), new(Text(action, "socket_name"), Text(action, "id"), Text(action, "obj_name")),
                        action.TryGetProperty("support_overlap_audio", out var overlap) && overlap.ValueKind == JsonValueKind.True));
                }

        var cues = new List<AnimationCue>();
        foreach (var group in Array(root, "m_track_group"))
        {
            if (!string.Equals(Text(group, "property_name"), "Notifier", StringComparison.Ordinal)) continue;
            foreach (var track in Array(group, "tracks"))
            {
                if (track.ValueKind != JsonValueKind.Object || !track.TryGetProperty("curve", out var curve)) continue;
                var trackName = Text(track, "property_name") ?? "Notifier";
                using var times = Array(curve, "key_times").GetEnumerator();
                using var values = Array(curve, "key_values").GetEnumerator();
                while (times.MoveNext() && values.MoveNext())
                {
                    if (times.Current.ValueKind != JsonValueKind.Number || !times.Current.TryGetDouble(out var time) ||
                        !double.IsFinite(time) || time < start || time > end ||
                        values.Current.ValueKind != JsonValueKind.String || values.Current.GetString() is not { } cue) continue;
                    if (actions.TryGetValue(cue, out var matches))
                        foreach (var match in matches)
                            cues.Add(new(time - start, trackName, cue, match.Type, match.Target.Name)
                                { SocketName = match.Target.Socket, ObjectId = match.Target.ObjectId, AllowAudioOverlap = match.Overlap });
                    else cues.Add(new(time - start, trackName, cue, null, null));
                }
            }
        }
        return new AnimationDescription(name, dependencies.Distinct(StringComparer.Ordinal).ToArray(),
            trackTypes.Order(StringComparer.Ordinal).ToArray(), start, end, rate, loop,
            cues.OrderBy(c => c.Time).ToArray());
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Number(JsonElement element, string name, double fallback = double.NaN) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) ? number :
        double.IsFinite(fallback) ? fallback : throw new InvalidDataException($"Invalid or missing {name}.");
}

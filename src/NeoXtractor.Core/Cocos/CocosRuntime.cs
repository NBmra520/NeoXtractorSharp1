using System.Text.Json.Nodes;

namespace NeoXtractor.Core.Cocos;

/// <summary>
/// 2D affine matrix in row-vector form (same convention as Avalonia's Matrix and
/// Qt's QTransform): x' = x * M11 + y * M21 + M31, y' = x * M12 + y * M22 + M32.
/// </summary>
public readonly struct CocosAffine
{
    public double M11 { get; }

    public double M12 { get; }

    public double M21 { get; }

    public double M22 { get; }

    public double M31 { get; }

    public double M32 { get; }

    public CocosAffine(double m11, double m12, double m21, double m22, double m31, double m32)
    {
        M11 = m11;
        M12 = m12;
        M21 = m21;
        M22 = m22;
        M31 = m31;
        M32 = m32;
    }

    public static CocosAffine Identity => new(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);

    public static CocosAffine Translate(double tx, double ty) => new(1.0, 0.0, 0.0, 1.0, tx, ty);

    public static CocosAffine Scale(double sx, double sy) => new(sx, 0.0, 0.0, sy, 0.0, 0.0);

    /// <summary>Maps y-down local coordinates to y-up Cocos coordinates (Qt->Cocos).</summary>
    public static CocosAffine FlipY(double height) => new(1.0, 0.0, 0.0, -1.0, 0.0, height);

    /// <summary>Applies <paramref name="this"/> first, then <paramref name="next"/>.</summary>
    public CocosAffine Then(CocosAffine next) => new(
        M11 * next.M11 + M12 * next.M21,
        M11 * next.M12 + M12 * next.M22,
        M21 * next.M11 + M22 * next.M21,
        M21 * next.M12 + M22 * next.M22,
        M31 * next.M11 + M32 * next.M21 + next.M31,
        M31 * next.M12 + M32 * next.M22 + next.M32);

    public (double X, double Y) Map(double x, double y) =>
        (x * M11 + y * M21 + M31, x * M12 + y * M22 + M32);

    public CocosAffine Invert()
    {
        double determinant = M11 * M22 - M12 * M21;
        if (Math.Abs(determinant) < 1e-12)
        {
            return Identity;
        }

        double m11 = M22 / determinant;
        double m12 = -M12 / determinant;
        double m21 = -M21 / determinant;
        double m22 = M11 / determinant;
        return new CocosAffine(
            m11,
            m12,
            m21,
            m22,
            -(M31 * m11 + M32 * m21),
            -(M31 * m12 + M32 * m22));
    }

    /// <summary>Axis-aligned bounds of the transformed rectangle (0, 0, width, height).</summary>
    public (double X, double Y, double Width, double Height) MapBounds(double width, double height)
    {
        var (x0, y0) = Map(0.0, 0.0);
        var (x1, y1) = Map(width, 0.0);
        var (x2, y2) = Map(0.0, height);
        var (x3, y3) = Map(width, height);
        double minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
        double minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        double maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        double maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        return (minX, minY, maxX - minX, maxY - minY);
    }
}

/// <summary>Overrides sampled from the animation timelines, keyed by actionTag.</summary>
public sealed class CocosAnimationOverrides
{
    private readonly Dictionary<int, Dictionary<string, JsonNode?>> _values = [];

    public bool IsEmpty => _values.Count == 0;

    public IReadOnlyDictionary<int, Dictionary<string, JsonNode?>> Values => _values;

    public void Set(int actionTag, string property, JsonNode? value)
    {
        if (!_values.TryGetValue(actionTag, out var nodeValues))
        {
            nodeValues = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            _values[actionTag] = nodeValues;
        }

        nodeValues[property] = value;
    }

    public bool TryGet(int actionTag, string property, out JsonNode? value)
    {
        value = null;
        return _values.TryGetValue(actionTag, out var nodeValues) &&
            nodeValues.TryGetValue(property, out value);
    }
}

/// <summary>
/// Pure helpers for the Cocos UI runtime: node transforms, editor paths and
/// animation sampling. Port of gui/widgets/viewers/cocos_viewer/cocos_runtime.py
/// (editor patch capture is intentionally left out: the port is read-only).
/// </summary>
public static class CocosRuntime
{
    /// <summary>Detail keys checked, in order, when looking for a node texture.</summary>
    public static readonly string[] ResourceDetailKeys =
    [
        "resource",
        "backgroundResource",
        "normalResource",
        "pressedResource",
        "disabledResource",
        "charMapResource",
        "barResource",
        "progressBarResource",
        "ballNormalResource",
        "ballPressedResource",
        "ballDisabledResource",
        "backgroundSelectedResource",
        "frontCrossResource",
    ];

    private static readonly string[] TimelineDefaultProperties =
    [
        "Position",
        "Scale",
        "RotationSkew",
        "AnchorPoint",
        "Alpha",
        "VisibleForFrame",
        "CColor",
        "FileData",
        "ActionValue",
        "BlendFunc",
    ];

    private static readonly HashSet<string> VectorProperties =
        new(StringComparer.Ordinal) { "Position", "Scale", "RotationSkew", "AnchorPoint" };

    public static double Number(JsonNode? value, double fallback = 0.0)
    {
        if (value is not JsonValue jsonValue)
        {
            return fallback;
        }

        if (jsonValue.TryGetValue<double>(out double asDouble))
        {
            return asDouble;
        }

        if (jsonValue.TryGetValue<int>(out int asInt))
        {
            return asInt;
        }

        if (jsonValue.TryGetValue<byte>(out var channel))
        {
            return channel;
        }

        if (jsonValue.TryGetValue<long>(out long asLong))
        {
            return asLong;
        }

        if (jsonValue.TryGetValue<float>(out float asFloat))
        {
            return asFloat;
        }

        return fallback;
    }

    public static int Integer(JsonNode? value, int fallback = 0)
    {
        double number = Number(value, fallback);
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            return fallback;
        }

        return (int)Math.Round(number);
    }

    public static bool Bool(JsonNode? value, bool fallback = false)
    {
        if (value is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<bool>(out bool asBool))
            {
                return asBool;
            }

            if (jsonValue.TryGetValue<int>(out int asInt))
            {
                return asInt != 0;
            }

            if (jsonValue.TryGetValue<double>(out double asDouble))
            {
                return Math.Abs(asDouble) > double.Epsilon;
            }
        }

        return fallback;
    }

    public static string? Text(JsonNode? value)
    {
        if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out string? text))
        {
            return text;
        }

        return null;
    }

    public static JsonObject? Object(JsonNode? value) => value as JsonObject;

    /// <summary>Reads a float from a point/size object ("position", "size", ...).</summary>
    public static double DictFloat(JsonNode? dict, string key, double fallback = 0.0) =>
        Number(Object(dict)?[key], fallback);

    /// <summary>resolve_primary_resource: first resource-ish detail that is populated.</summary>
    public static JsonNode? ResolvePrimaryResource(JsonNode? details)
    {
        if (details is not JsonObject dictionary)
        {
            return null;
        }

        foreach (string key in ResourceDetailKeys)
        {
            JsonNode? value = dictionary[key];
            if (value is JsonObject resource &&
                (!string.IsNullOrEmpty(Text(resource["path"])) || !string.IsNullOrEmpty(Text(resource["plist"]))))
            {
                return resource;
            }

            if (value is JsonValue valueNode && !string.IsNullOrEmpty(Text(valueNode)))
            {
                return valueNode;
            }
        }

        return null;
    }

    public static bool IgnoreAnchor(JsonObject node)
    {
        if (node.TryGetPropertyValue("ignoreAnchorPointForPosition", out JsonNode? explicitValue) &&
            explicitValue is not null)
        {
            return Bool(explicitValue);
        }

        string classname = NodeClass(node);
        return classname is "Scene" or "Layer" or "LayerColor" or "LayerGradient";
    }

    /// <summary>_node_local_cocos_transform: position/rotation/scale about the anchor.</summary>
    public static CocosAffine BuildLocalTransform(JsonObject node, double width, double height,
        CocosAnimationOverrides? overrides = null)
    {
        var position = EffectiveProperty(node, overrides, "Position");
        var scale = EffectiveProperty(node, overrides, "Scale");
        var anchor = EffectiveProperty(node, overrides, "AnchorPoint");
        double posX = DictFloat(position, "x");
        double posY = DictFloat(position, "y");
        double scaleX = DictFloat(scale, "x", 1.0);
        double scaleY = DictFloat(scale, "y", 1.0);
        double anchorX = width * DictFloat(anchor, "x");
        double anchorY = height * DictFloat(anchor, "y");

        if (IgnoreAnchor(node))
        {
            posX += anchorX;
            posY += anchorY;
        }

        return CocosAffine.Translate(-anchorX, -anchorY)
            .Then(CocosAffine.Scale(scaleX, scaleY))
            .Then(RotationBasis(node, overrides))
            .Then(CocosAffine.Translate(posX, posY));
    }

    /// <summary>_node_rotation_basis: independent X/Y skew angles in degrees.</summary>
    public static CocosAffine RotationBasis(JsonObject node, CocosAnimationOverrides? overrides = null)
    {
        var rotation = EffectiveProperty(node, overrides, "RotationSkew");
        double rotationX = DictFloat(rotation, "x") * Math.PI / 180.0;
        double rotationY = DictFloat(rotation, "y") * Math.PI / 180.0;
        return new CocosAffine(
            Math.Cos(rotationY),
            -Math.Sin(rotationY),
            Math.Sin(rotationX),
            Math.Cos(rotationX),
            0.0,
            0.0);
    }

    public static (double Width, double Height) LayoutSize(JsonObject node)
    {
        var width = Math.Max(0, DictFloat(node["size"], "width"));
        var height = Math.Max(0, DictFloat(node["size"], "height"));
        // Unconstrained rich text can store an enormous line limit in the width field.
        if (width >= 1_000_000 && NodeClass(node) == "RichTextEx")
        {
            var text = Text(node["details"]?["text"]);
            width = height * Math.Clamp(text?.Length ?? 0, 0, 128);
        }
        return (width, height);
    }

    public static (double Width, double Height) CanvasSize(JsonObject root)
    {
        var bounds = CanvasBounds(root);
        return (bounds.Width, bounds.Height);
    }

    public static (double X, double Y, double Width, double Height) CanvasBounds(JsonObject root)
    {
        double width = DictFloat(root["size"], "width");
        double height = DictFloat(root["size"], "height");
        if (width > 1.0 && height > 1.0)
        {
            return (0, 0, width, height);
        }

        // Component roots have no canvas. Their origin can be inside or above the visible content.
        double left = double.PositiveInfinity, bottom = double.PositiveInfinity;
        double right = double.NegativeInfinity, top = double.NegativeInfinity;
        Measure(root, CocosAffine.Identity);
        return right > left && top > bottom ? (left, bottom, right - left, top - bottom) : (0, 0, 1280, 720);

        void Measure(JsonObject node, CocosAffine parent)
        {
            if (!Bool(node["visible"], true)) return;
            var (w, h) = LayoutSize(node);
            var transform = BuildLocalTransform(node, w, h).Then(parent);
            if (w > 0 && h > 0)
            {
                var rect = transform.MapBounds(w, h);
                if (!double.IsFinite(rect.X + rect.Y + rect.Width + rect.Height)) return;
                left = Math.Min(left, rect.X);
                bottom = Math.Min(bottom, rect.Y);
                right = Math.Max(right, rect.X + rect.Width);
                top = Math.Max(top, rect.Y + rect.Height);
                if (Bool(node["details"]?["clipEnabled"])) return;
            }
            if (node["children"] is JsonArray nested)
                foreach (var child in nested.OfType<JsonObject>()) Measure(child, transform);
        }
    }

    public static string NodeLabel(JsonObject node)
    {
        string? name = Text(node["name"]);
        if (!string.IsNullOrEmpty(name))
        {
            return name;
        }

        return Text(node["classname"]) ?? "Node";
    }

    public static string NodeClass(JsonObject node) =>
        Text(node["classname"]) ?? Text(node["class"]) ?? string.Empty;

    public static string ChildPath(string parentPath, JsonObject node, int index) =>
        $"{parentPath}/{NodeLabel(node)}[{index}]";

    /// <summary>assign_editor_paths: root is "/Name[0]", children append "/Name[i]".</summary>
    public static string RootPath(JsonObject root) => ChildPath(string.Empty, root, 0);

    /// <summary>Depth-first enumeration with the same editor paths assign_editor_paths builds.</summary>
    public static IEnumerable<(string Path, JsonObject Node)> EnumerateWithPaths(JsonObject root)
    {
        var pending = new Stack<(string Path, JsonObject Node)>();
        pending.Push((RootPath(root), root));
        while (pending.Count > 0)
        {
            var (path, node) = pending.Pop();
            yield return (path, node);

            if (node["children"] is JsonArray children)
            {
                for (int index = children.Count - 1; index >= 0; index--)
                {
                    if (children[index] is JsonObject child)
                    {
                        pending.Push((ChildPath(path, child, index), child));
                    }
                }
            }
        }
    }

    public static JsonObject? FindNodeByPath(JsonObject? root, string? path)
    {
        if (root is null || string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var (candidatePath, node) in EnumerateWithPaths(root))
        {
            if (string.Equals(candidatePath, path, StringComparison.Ordinal))
            {
                return node;
            }
        }

        return null;
    }

    /// <summary>animation_clip_range.</summary>
    public static (double Start, double End) AnimationClipRange(JsonObject? animation, string? clipName)
    {
        if (animation is null)
        {
            return (0.0, 0.0);
        }

        JsonArray? clips = animation["clips"] as JsonArray;
        double duration = Number(animation["duration"]);

        if (!string.IsNullOrEmpty(clipName) && clips is not null)
        {
            foreach (JsonNode? entry in clips)
            {
                if (entry is not JsonObject clip ||
                    !string.Equals(Text(clip["name"]), clipName, StringComparison.Ordinal))
                {
                    continue;
                }

                double end = Number(clip["endIndex"], duration);
                return (Number(clip["startIndex"]), end);
            }
        }

        if (clips is { Count: > 0 } && clips[0] is JsonObject first)
        {
            return (Number(first["startIndex"]), Number(first["endIndex"], duration));
        }

        return (0.0, duration);
    }

    /// <summary>sample_timeline_value: interpolates vector/alpha/colour frames.</summary>
    public static JsonNode? SampleTimelineValue(
        string propertyName,
        JsonArray? frames,
        double frameIndex,
        JsonNode? defaultValue)
    {
        if (frames is null || frames.Count == 0)
        {
            return null;
        }

        var ordered = new List<(double Index, JsonObject Frame)>(frames.Count);
        foreach (JsonNode? entry in frames)
        {
            if (entry is JsonObject frame)
            {
                ordered.Add((Number(frame["frameIndex"]), frame));
            }
        }

        if (ordered.Count == 0)
        {
            return null;
        }

        ordered.Sort((left, right) => left.Index.CompareTo(right.Index));

        double firstIndex = ordered[0].Index;
        if (frameIndex < firstIndex)
        {
            return defaultValue;
        }

        if (NearlyEqual(frameIndex, firstIndex))
        {
            return ordered[0].Frame["value"];
        }

        for (int index = 1; index < ordered.Count; index++)
        {
            var previous = ordered[index - 1];
            var current = ordered[index];
            if (frameIndex < current.Index)
            {
                if (current.Index <= previous.Index)
                {
                    return current.Frame["value"];
                }

                double factor = (frameIndex - previous.Index) / (current.Index - previous.Index);
                bool tween = Bool(previous.Frame["tween"], true);
                JsonNode? previousValue = previous.Frame["value"];
                JsonNode? currentValue = current.Frame["value"];

                if (VectorProperties.Contains(propertyName) && tween)
                {
                    return LerpVector(previousValue, currentValue, factor);
                }

                if (propertyName == "Alpha" && tween)
                {
                    double start = Number(previousValue, 255.0);
                    double end = Number(currentValue, 255.0);
                    return JsonValue.Create((int)Math.Round(start + (end - start) * factor));
                }

                if (propertyName == "CColor" && tween)
                {
                    return LerpColor(previousValue, currentValue, factor);
                }

                return previousValue;
            }

            if (NearlyEqual(frameIndex, current.Index))
            {
                return current.Frame["value"];
            }
        }

        return ordered[^1].Frame["value"];
    }

    /// <summary>Collects the animation overrides that apply at the current frame.</summary>
    public static CocosAnimationOverrides BuildAnimationState(
        JsonObject? animation,
        string? clipName,
        double frameCursor,
        JsonObject? root)
    {
        var overrides = new CocosAnimationOverrides();
        if (animation is null)
        {
            return overrides;
        }

        var (start, end) = AnimationClipRange(animation, clipName);
        double length = Math.Max(end - start + (end >= start ? 1.0 : 0.0), 0.0);
        double absoluteFrame = length <= 0.0 ? start : start + frameCursor % length;

        Dictionary<int, Dictionary<string, JsonNode?>> defaults = CollectActionTagDefaults(root);

        if (animation["timelines"] is not JsonArray timelines)
        {
            return overrides;
        }

        foreach (JsonNode? entry in timelines)
        {
            if (entry is not JsonObject timeline)
            {
                continue;
            }

            JsonNode? tagNode = timeline["actionTag"];
            string? property = Text(timeline["property"]);
            if (tagNode is null || string.IsNullOrEmpty(property))
            {
                continue;
            }

            int actionTag = Integer(tagNode);
            JsonNode? fallback = defaults.TryGetValue(actionTag, out var nodeDefaults) &&
                nodeDefaults.TryGetValue(property, out JsonNode? defaultNode)
                ? defaultNode
                : null;

            JsonNode? value = SampleTimelineValue(
                property,
                timeline["frames"] as JsonArray,
                absoluteFrame,
                fallback);
            if (value is null)
            {
                continue;
            }

            overrides.Set(actionTag, property, value);
        }

        return overrides;
    }

    /// <summary>Reads a node property, preferring the animated override when present.</summary>
    public static JsonNode? EffectiveProperty(
        JsonObject node,
        CocosAnimationOverrides? overrides,
        string propertyName)
    {
        if (overrides is not null &&
            TryGetActionTag(node, out int actionTag) &&
            overrides.TryGet(actionTag, propertyName, out JsonNode? animated) &&
            animated is not null)
        {
            return animated;
        }

        return propertyName switch
        {
            "Position" => node["position"],
            "Scale" => node["scale"],
            "RotationSkew" => node["rotationSkew"],
            "AnchorPoint" => node["anchorPoint"],
            "Alpha" => node["alpha"],
            "VisibleForFrame" => node["visible"],
            "CColor" => node["color"],
            "FileData" => ResolvePrimaryResource(node["details"]),
            "ActionValue" => node["details"]?["currentAnimation"],
            "BlendFunc" => node["details"]?["blendFunc"],
            _ => node[propertyName],
        };
    }

    public static bool TryGetActionTag(JsonObject node, out int actionTag)
    {
        actionTag = 0;
        JsonNode? tagNode = node["actionTag"];
        if (tagNode is null)
        {
            return false;
        }

        actionTag = Integer(tagNode);
        return true;
    }

    private static Dictionary<int, Dictionary<string, JsonNode?>> CollectActionTagDefaults(JsonObject? root)
    {
        var defaults = new Dictionary<int, Dictionary<string, JsonNode?>>();
        if (root is null)
        {
            return defaults;
        }

        foreach (var (_, node) in EnumerateWithPaths(root))
        {
            if (!TryGetActionTag(node, out int actionTag))
            {
                continue;
            }

            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (string property in TimelineDefaultProperties)
            {
                values[property] = EffectiveProperty(node, null, property);
            }

            defaults[actionTag] = values;
        }

        return defaults;
    }

    private static bool NearlyEqual(double left, double right) => Math.Abs(left - right) < 1e-9;

    private static JsonNode? LerpVector(JsonNode? start, JsonNode? end, double factor)
    {
        if (start is not JsonObject startObject || end is not JsonObject endObject)
        {
            return start is JsonObject ? start : end is JsonObject ? end : null;
        }

        return new JsonObject
        {
            ["x"] = Math.Round(Number(startObject["x"]) + (Number(endObject["x"]) - Number(startObject["x"])) * factor, 4),
            ["y"] = Math.Round(Number(startObject["y"]) + (Number(endObject["y"]) - Number(startObject["y"])) * factor, 4),
        };
    }

    private static JsonNode? LerpColor(JsonNode? start, JsonNode? end, double factor)
    {
        if (start is not JsonObject startObject || end is not JsonObject endObject)
        {
            return start is JsonObject ? start : end is JsonObject ? end : null;
        }

        var result = new JsonObject();
        foreach (string channel in new[] { "a", "r", "g", "b" })
        {
            double value = Number(startObject[channel]) +
                (Number(endObject[channel]) - Number(startObject[channel])) * factor;
            result[channel] = (int)Math.Round(value);
        }

        return result;
    }
}

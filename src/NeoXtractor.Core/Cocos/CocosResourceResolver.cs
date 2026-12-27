using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Core.Cocos;

/// <summary>A decoded texture plus the cache key identifying its source entry.</summary>
public sealed class CocosTexture
{
    public CocosTexture(string cacheKey, ImageData image)
    {
        CacheKey = cacheKey;
        Image = image;
    }

    public string CacheKey { get; }

    public ImageData Image { get; }
}

/// <summary>
/// Resolves Cocos UI texture names against an archive, decoding PNG payloads with
/// a caller supplied decoder (the kernel has no image codec for PNG) and
/// CompBlks/cbk payloads with <see cref="TextureConverter"/>.
/// Port of gui/widgets/viewers/cocos_viewer/cocos_file_resolver.py.
/// </summary>
public sealed partial class CocosResourceResolver
{
    private readonly IArchiveReader? _archive;
    private readonly Func<byte[], ImageData?>? _decodePng;
    private readonly string _sourceDirectory;
    private readonly string _packageRoot;
    private readonly string _sourcePath;
    private readonly Dictionary<JsonObject, string> _projectDirectories = [];
    private readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int>? _visibleFiles;
    private readonly Dictionary<string, CocosTexture?> _imageCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, string Name), ImageData?> _spriteCache = [];
    private readonly Dictionary<string, Dictionary<string, object?>?> _plistCache = new(StringComparer.Ordinal);

    public CocosResourceResolver(
        IArchiveReader? archive,
        Func<byte[], ImageData?>? decodePng,
        string? sourcePath = null)
    {
        _archive = archive;
        _decodePng = decodePng;
        _sourcePath = (sourcePath ?? "").Replace('\\', '/').TrimStart('/');
        _sourceDirectory = GetDirectory(_sourcePath);
        _packageRoot = archive is IArchiveDependencySource && archive is IPathMappedArchive { IndexPath: { } index }
            ? Path.GetFileNameWithoutExtension(index) : "";
    }

    public bool HasArchive => _archive is not null;
    public IReadOnlyCollection<string> Missing => _missing;

    /// <summary>Expands static project instances into a preview tree, keeping the owning CSB's resource directory.</summary>
    public int ExpandProjects(JsonObject root)
    {
        if (_archive is null) return 0;
        var templates = new Dictionary<string, (JsonObject Root, int Size)?>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _sourcePath };
        var count = 0;
        // Limit the total cloned nodes, including repeated instances of small templates.
        var remaining = 16_384;
        Expand(root, _sourceDirectory);
        return count;

        void Expand(JsonObject tree, string directory)
        {
            // Snapshot this file's nodes before adding children with their own action-tag namespace.
            foreach (var (_, node) in CocosRuntime.EnumerateWithPaths(tree).ToArray())
            {
                if (tree != root)
                {
                    node.Remove("actionTag");
                    if (directory != _sourceDirectory) _projectDirectories[node] = directory;
                }
                if (CocosRuntime.NodeClass(node) != "ProjectNode" ||
                    CocosRuntime.Text(node["details"]?["projectFile"]) is not { Length: > 0 } file ||
                    !file.EndsWith(".csb", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(file))) continue;

                var found = false;
                foreach (var path in ResolvePaths(file, directory))
                {
                    if (active.Contains(path) || active.Count >= 12 || remaining <= 0) break;
                    if (!templates.TryGetValue(path, out var template))
                    {
                        try
                        {
                            if (ReadFile(path) is { } data && CocosBinaryParser.Parse(data.Data, path)["root"] is JsonObject child)
                                template = (child, CocosRuntime.EnumerateWithPaths(child).Count());
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
                        {
                            // Missing optional projects must leave their parent usable.
                        }
                        templates[path] = template;
                    }
                    if (template is not { } source) continue;
                    if (source.Size > remaining) break;
                    remaining -= source.Size;
                    var instance = source.Root.DeepClone().AsObject();
                    active.Add(path);
                    Expand(instance, GetDirectory(path));
                    active.Remove(path);
                    var children = node["children"] as JsonArray;
                    if (children is null) node["children"] = children = [];
                    children.Insert(0, instance);
                    count++;
                    found = true;
                    break;
                }
                if (!found) _missing.Add(file);
            }
        }
    }

    /// <summary>load_resource: accepts a path string or a {path, plist} resource object.</summary>
    public CocosTexture? LoadResource(JsonNode? resource, JsonObject? owner = null)
    {
        if (resource is null)
        {
            return null;
        }

        string? path = null;
        string? plist = null;
        if (resource is JsonValue value)
        {
            path = CocosRuntime.Text(value);
        }
        else if (resource is JsonObject dictionary)
        {
            path = CocosRuntime.Text(dictionary["path"]);
            plist = CocosRuntime.Text(dictionary["plist"]);
        }

        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var directory = owner is not null && _projectDirectories.TryGetValue(owner, out var local)
            ? local : _sourceDirectory;
        if (!string.IsNullOrEmpty(plist))
        {
            var sprite = LoadSpriteFrame(plist, path, directory);
            if (sprite is not null)
            {
                return sprite;
            }
        }

        var texture = Load(path, directory);
        if (texture is null && _archive is not null) _missing.Add(path);
        return texture;
    }

    public CocosTexture? Load(string relativePath) => Load(relativePath, _sourceDirectory);

    private CocosTexture? Load(string relativePath, string directory)
    {
        foreach (var path in ResolvePaths(relativePath, directory))
        {
            if (!_imageCache.TryGetValue(path, out var texture))
            {
                texture = ReadImage(path);
                _imageCache[path] = texture;
            }
            if (texture is not null) return texture;
        }
        return null;
    }

    private CocosTexture? ReadImage(string path)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var stem = StripExtension(path);
        foreach (var candidate in BuildExtensionCandidates(extension))
        {
            var key = stem + "." + candidate;
            try
            {
                if (ReadFile(key) is { } file && Decode(file.Data, file.Extension) is { } image)
                    return new CocosTexture("image:" + key, image);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                InvalidOperationException or NotSupportedException or OverflowException)
            {
                // Other encodings of this texture may still be available.
            }
        }
        return null;
    }

    public CocosTexture? LoadSpriteFrame(string plistRelativePath, string spriteName) =>
        LoadSpriteFrame(plistRelativePath, spriteName, _sourceDirectory);

    private CocosTexture? LoadSpriteFrame(string plistRelativePath, string spriteName, string directory)
    {
        if (string.IsNullOrEmpty(spriteName)) return null;
        foreach (var path in ResolvePaths(plistRelativePath, directory))
        {
            var key = (path, spriteName);
            if (!_spriteCache.TryGetValue(key, out var sprite))
            {
                sprite = ExtractSpriteFrame(path, spriteName);
                _spriteCache[key] = sprite;
            }
            if (sprite is not null) return new CocosTexture($"sprite:{path}:{spriteName}", sprite);
        }
        return null;
    }

    public void Clear()
    {
        _visibleFiles = null;
        _projectDirectories.Clear();
        _missing.Clear();
        _imageCache.Clear();
        _spriteCache.Clear();
        _plistCache.Clear();
    }

    private ImageData? ExtractSpriteFrame(string plistRelativePath, string spriteName)
    {
        if (_archive is null)
        {
            return null;
        }

        Dictionary<string, object?>? atlas = LoadPlist(plistRelativePath);
        if (atlas is null ||
            !atlas.TryGetValue("frames", out object? framesValue) ||
            framesValue is not Dictionary<string, object?> frames)
        {
            return null;
        }

        string? frameKey = FindFrameKey(frames, spriteName);
        if (frameKey is null || frames[frameKey] is not Dictionary<string, object?> frame)
        {
            return null;
        }

        string atlasName = string.Empty;
        if (atlas.TryGetValue("metadata", out object? metadataValue) &&
            metadataValue is Dictionary<string, object?> metadata)
        {
            atlasName = GetString(metadata, "realTextureFileName") ??
                GetString(metadata, "textureFileName") ??
                string.Empty;
        }

        if (string.IsNullOrEmpty(atlasName))
        {
            atlasName = Path.GetFileNameWithoutExtension(plistRelativePath) + ".png";
        }

        var atlasTexture = Load(atlasName, GetDirectory(plistRelativePath));
        if (atlasTexture is null)
        {
            return null;
        }

        var frameRect = ParseNumbers(GetString(frame, "frame"), 4);
        var sourceSize = ParseNumbers(GetString(frame, "sourceSize"), 2);
        var sourceRect = ParseNumbers(GetString(frame, "sourceColorRect"), 4);
        if (frameRect is null || sourceSize is null)
        {
            return null;
        }

        ImageData? crop = Crop(
            atlasTexture.Image,
            (int)Math.Round(frameRect[0]),
            (int)Math.Round(frameRect[1]),
            (int)Math.Round(frameRect[2]),
            (int)Math.Round(frameRect[3]));
        if (crop is null)
        {
            return null;
        }

        if (frame.TryGetValue("rotated", out object? rotatedValue) && rotatedValue is true)
        {
            crop = RotateClockwise(crop);
        }

        if (sourceRect is null)
        {
            return crop;
        }

        return Composite(
            crop,
            (int)Math.Round(sourceSize[0]),
            (int)Math.Round(sourceSize[1]),
            (int)Math.Round(sourceRect[0]),
            (int)Math.Round(sourceRect[1]));
    }

    private Dictionary<string, object?>? LoadPlist(string path)
    {
        if (_archive is null)
        {
            return null;
        }

        if (_plistCache.TryGetValue(path, out Dictionary<string, object?>? cached))
        {
            return cached;
        }

        Dictionary<string, object?>? parsed = null;
        try
        {
            if (ReadFile(path) is not { } file) return _plistCache[path] = null;
            using var stream = new MemoryStream(file.Data, writable: false);
            XDocument document = XDocument.Load(stream);
            XElement? plist = document.Root;
            XElement? dict = plist?.Elements().FirstOrDefault(element => element.Name.LocalName == "dict");
            if (dict is not null)
            {
                parsed = ParsePlistDict(dict);
            }
        }
        catch (Exception)
        {
            parsed = null;
        }

        _plistCache[path] = parsed;
        return parsed;
    }

    private (byte[] Data, string Extension)? ReadFile(string path)
    {
        if (_archive is null) return null;
        if (_archive is IArchiveDependencySource)
        {
            // Keep the package prefix on the request. A folder such as common/ is
            // relative to the UI package and must not select an unrelated index.
            var data = _archive.ReadResource(path);
            // Some atlas metadata retains mixed case after packaging lowercased filenames.
            if (data is null)
            {
                var lower = path.ToLowerInvariant();
                if (lower != path) data = _archive.ReadResource(lower);
            }
            return data is { Length: > 0 } ? (data, Path.GetExtension(path).TrimStart('.').ToLowerInvariant()) : null;
        }

        var index = ResolveIndex(path);
        if (index < 0 || index >= _archive.FileCount) return null;
        var handle = _archive.GetEntryHandle(index);
        var entry = handle.FindCached() is { DataReleased: false } cached ? cached : handle.Decode();
        return entry.Data.Length > 0 ? (entry.Data, entry.Extension.ToLowerInvariant()) : null;
    }

    private IEnumerable<string> ResolvePaths(string reference, string directory)
    {
        if (_archive is null || string.IsNullOrWhiteSpace(reference)) yield break;
        var path = reference.Trim().Replace('\\', '/');
        if (path.Contains(':') || path.Contains('\0') || path.StartsWith("//", StringComparison.Ordinal)) yield break;
        var root = _packageRoot.Length == 0 ? "" : _packageRoot + "/";
        var absolute = path.StartsWith('/') || (root.Length > 0 && path.StartsWith(root, StringComparison.Ordinal));
        path = path.TrimStart('/');
        if (root.Length > 0 && path.StartsWith(root, StringComparison.Ordinal)) path = path[root.Length..];
        if (root.Length > 0 && directory.StartsWith(root, StringComparison.Ordinal)) directory = directory[root.Length..];
        else if (directory == _packageRoot) directory = "";

        var local = absolute || directory.Length == 0 ? null : Normalize(directory + "/" + path);
        if (local is not null) yield return root + local;
        var fallback = Normalize(path);
        if (fallback is not null && fallback != local) yield return root + fallback;
    }

    private static string? Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(part);
        }
        return parts.Count == 0 ? null : string.Join('/', parts);
    }

    private ImageData? Decode(byte[] data, string extension)
    {
        bool compBlks = data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual("CompBlks"u8);
        if (compBlks || extension is "cbk")
        {
            return TextureConverter.Convert(data, "cbk");
        }

        if (extension is "png" or "jpg" or "jpeg" or "bmp" or "gif" or "webp")
        {
            return _decodePng?.Invoke(data);
        }

        try
        {
            return TextureConverter.Convert(data, extension);
        }
        catch (Exception)
        {
            return _decodePng?.Invoke(data);
        }
    }

    private int ResolveIndex(string path)
    {
        if (_archive is null) return -1;
        var index = _archive.FindEntryByPathHash(path);
        if (index >= 0) return index;
        if (_visibleFiles is null)
        {
            _visibleFiles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _archive.EnumerateEntries())
                _visibleFiles.TryAdd(entry.Info.Filename.Replace('\\', '/').TrimStart('/'), entry.Ordinal);
        }
        return _visibleFiles.GetValueOrDefault(path, -1);
    }

    private static readonly string[] TextureExtensions =
        ["dds", "png", "cbk", "jpg", "jpeg", "tga", "ktx", "astc", "pvr", "webp", "bmp"];

    private static IEnumerable<string> BuildExtensionCandidates(string extension)
    {
        if (extension.Length > 0) yield return extension;
        foreach (var known in TextureExtensions)
            if (known != extension) yield return known;
    }

    private static string StripExtension(string path)
    {
        int slash = path.LastIndexOf('/');
        int dot = path.LastIndexOf('.');
        return dot > slash ? path[..dot] : path;
    }

    private static string GetDirectory(string path)
    {
        int slash = path.Replace('\\', '/').LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string? FindFrameKey(Dictionary<string, object?> frames, string spriteName)
    {
        if (frames.ContainsKey(spriteName))
        {
            return spriteName;
        }

        string bare = StripExtension(spriteName);
        foreach (string key in frames.Keys)
        {
            if (string.Equals(key, spriteName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(StripExtension(key), bare, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    private static string? GetString(Dictionary<string, object?> dictionary, string key) =>
        dictionary.TryGetValue(key, out object? value) ? value as string : null;

    private static double[]? ParseNumbers(string? raw, int expected)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var values = new List<double>(expected);
        foreach (Match match in NumberPattern().Matches(raw))
        {
            if (double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                values.Add(value);
            }
        }

        return values.Count == expected ? values.ToArray() : null;
    }

    private static Dictionary<string, object?> ParsePlistDict(XElement dict)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var children = dict.Elements().ToList();
        for (int index = 0; index + 1 < children.Count; index += 2)
        {
            if (children[index].Name.LocalName != "key")
            {
                continue;
            }

            result[children[index].Value] = ParsePlistValue(children[index + 1]);
        }

        return result;
    }

    private static object? ParsePlistValue(XElement element)
    {
        switch (element.Name.LocalName)
        {
            case "dict":
                return ParsePlistDict(element);
            case "array":
                return element.Elements().Select(ParsePlistValue).ToList();
            case "string":
            case "data":
            case "date":
                return element.Value;
            case "integer":
                return long.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integer)
                    ? integer
                    : 0L;
            case "real":
                return double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double real)
                    ? real
                    : 0.0;
            case "true":
                return true;
            case "false":
                return false;
            default:
                return element.Value;
        }
    }

    private static ImageData? Crop(ImageData source, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        int left = Math.Max(0, x);
        int top = Math.Max(0, y);
        int right = Math.Min(source.Width, x + width);
        int bottom = Math.Min(source.Height, y + height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        var rgba = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
        {
            int sourceY = top + row;
            if (sourceY >= bottom)
            {
                break;
            }

            for (int column = 0; column < width; column++)
            {
                int sourceX = left + column;
                if (sourceX >= right)
                {
                    break;
                }

                int sourceOffset = (sourceY * source.Width + sourceX) * 4;
                int targetOffset = (row * width + column) * 4;
                rgba[targetOffset] = source.Rgba[sourceOffset];
                rgba[targetOffset + 1] = source.Rgba[sourceOffset + 1];
                rgba[targetOffset + 2] = source.Rgba[sourceOffset + 2];
                rgba[targetOffset + 3] = source.Rgba[sourceOffset + 3];
            }
        }

        return new ImageData(width, height, rgba);
    }

    private static ImageData RotateClockwise(ImageData source)
    {
        int width = source.Height;
        int height = source.Width;
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int sourceX = y;
                int sourceY = source.Height - 1 - x;
                int sourceOffset = (sourceY * source.Width + sourceX) * 4;
                int targetOffset = (y * width + x) * 4;
                rgba[targetOffset] = source.Rgba[sourceOffset];
                rgba[targetOffset + 1] = source.Rgba[sourceOffset + 1];
                rgba[targetOffset + 2] = source.Rgba[sourceOffset + 2];
                rgba[targetOffset + 3] = source.Rgba[sourceOffset + 3];
            }
        }

        return new ImageData(width, height, rgba);
    }

    private static ImageData? Composite(ImageData source, int canvasWidth, int canvasHeight, int offsetX, int offsetY)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            return null;
        }

        var rgba = new byte[canvasWidth * canvasHeight * 4];
        for (int row = 0; row < source.Height; row++)
        {
            int targetY = offsetY + row;
            if (targetY < 0 || targetY >= canvasHeight)
            {
                continue;
            }

            for (int column = 0; column < source.Width; column++)
            {
                int targetX = offsetX + column;
                if (targetX < 0 || targetX >= canvasWidth)
                {
                    continue;
                }

                int sourceOffset = (row * source.Width + column) * 4;
                int targetOffset = (targetY * canvasWidth + targetX) * 4;
                rgba[targetOffset] = source.Rgba[sourceOffset];
                rgba[targetOffset + 1] = source.Rgba[sourceOffset + 1];
                rgba[targetOffset + 2] = source.Rgba[sourceOffset + 2];
                rgba[targetOffset + 3] = source.Rgba[sourceOffset + 3];
            }
        }

        return new ImageData(canvasWidth, canvasHeight, rgba);
    }

    [GeneratedRegex(@"-?\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;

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
    private readonly string? _sourcePath;
    private readonly Dictionary<string, int> _fileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ImageData?> _imageCache = [];
    private readonly Dictionary<(int Row, string Name), ImageData?> _spriteCache = [];
    private readonly Dictionary<int, Dictionary<string, object?>?> _plistCache = [];

    public CocosResourceResolver(
        IArchiveReader? archive,
        Func<byte[], ImageData?>? decodePng,
        string? sourcePath = null)
    {
        _archive = archive;
        _decodePng = decodePng;
        _sourcePath = sourcePath;
    }

    public bool HasArchive => _archive is not null;

    /// <summary>load_resource: accepts a path string or a {path, plist} resource object.</summary>
    public CocosTexture? LoadResource(JsonNode? resource)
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

        if (!string.IsNullOrEmpty(plist))
        {
            var sprite = LoadSpriteFrame(plist, path);
            if (sprite is not null)
            {
                return sprite;
            }
        }

        return Load(path);
    }

    /// <summary>load: find the entry by name and decode it, caching by archive row.</summary>
    public CocosTexture? Load(string relativePath)
    {
        if (_archive is null || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        int index = ResolveIndex(relativePath);
        if (index < 0 || index >= _archive.FileCount)
        {
            return null;
        }

        if (_imageCache.TryGetValue(index, out ImageData? cached))
        {
            return cached is null ? null : new CocosTexture($"entry:{index}", cached);
        }

        ImageData? image = null;
        try
        {
            image = Decode(ReadDependency(_archive, index));
        }
        catch (Exception)
        {
            image = null;
        }

        _imageCache[index] = image;
        return image is null ? null : new CocosTexture($"entry:{index}", image);
    }

    /// <summary>load_sprite_frame: crop one frame out of a .plist texture atlas.</summary>
    public CocosTexture? LoadSpriteFrame(string plistRelativePath, string spriteName)
    {
        if (_archive is null || string.IsNullOrEmpty(plistRelativePath) || string.IsNullOrEmpty(spriteName))
        {
            return null;
        }

        int index = ResolveIndex(plistRelativePath);
        if (index < 0 || index >= _archive.FileCount)
        {
            return null;
        }

        var cacheKey = (index, spriteName);
        if (_spriteCache.TryGetValue(cacheKey, out ImageData? cached))
        {
            return cached is null ? null : new CocosTexture($"sprite:{index}:{spriteName}", cached);
        }

        ImageData? sprite = ExtractSpriteFrame(plistRelativePath, index, spriteName);
        _spriteCache[cacheKey] = sprite;
        return sprite is null ? null : new CocosTexture($"sprite:{index}:{spriteName}", sprite);
    }

    public void Clear()
    {
        _fileCache.Clear();
        _imageCache.Clear();
        _spriteCache.Clear();
        _plistCache.Clear();
    }

    private ImageData? ExtractSpriteFrame(string plistRelativePath, int plistIndex, string spriteName)
    {
        if (_archive is null)
        {
            return null;
        }

        Dictionary<string, object?>? atlas = LoadPlist(plistIndex);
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

        string directory = GetDirectory(plistRelativePath);
        CocosTexture? atlasTexture = Load(string.IsNullOrEmpty(directory) ? atlasName : $"{directory}/{atlasName}")
            ?? Load(atlasName);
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

    private Dictionary<string, object?>? LoadPlist(int index)
    {
        if (_archive is null)
        {
            return null;
        }

        if (_plistCache.TryGetValue(index, out Dictionary<string, object?>? cached))
        {
            return cached;
        }

        Dictionary<string, object?>? parsed = null;
        try
        {
            ArchiveEntry entry = ReadDependency(_archive, index);
            using var stream = new MemoryStream(entry.Data);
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

        _plistCache[index] = parsed;
        return parsed;
    }

    private static ArchiveEntry ReadDependency(IArchiveReader archive, int index)
    {
        var handle = archive.GetEntryHandle(index);
        return handle.FindCached() is { DataReleased: false } cached ? cached : handle.Decode();
    }

    private ImageData? Decode(ArchiveEntry entry)
    {
        byte[] data = entry.Data;
        if (data.Length == 0)
        {
            return null;
        }

        string extension = entry.Extension.ToLowerInvariant();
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

    /// <summary>Finds the index of the entry whose name best matches the relative path.</summary>
    private int ResolveIndex(string relativePath)
    {
        if (_archive is null)
        {
            return -1;
        }

        string normalized = relativePath.Replace('\\', '/').Trim();
        if (_fileCache.TryGetValue(normalized, out int cached))
        {
            return cached;
        }

        string withoutExtension = StripExtension(normalized);
        if (withoutExtension.Length == 0)
        {
            return -1;
        }

        int exact = -1;
        int suffix = -1;
        int contains = -1;
        foreach (var entry in _archive.EnumerateEntries())
        {
            var index = entry.Ordinal;
            string filename = entry.Info.Filename.Replace('\\', '/');
            string filenameWithoutExtension = StripExtension(filename);
            if (string.Equals(filename, normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filenameWithoutExtension, withoutExtension, StringComparison.OrdinalIgnoreCase))
            {
                exact = index;
                break;
            }

            if (suffix < 0 &&
                (filename.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase) ||
                 filename.EndsWith("/" + withoutExtension, StringComparison.OrdinalIgnoreCase)))
            {
                suffix = index;
            }

            if (contains < 0 &&
                filenameWithoutExtension.Contains(withoutExtension, StringComparison.OrdinalIgnoreCase))
            {
                contains = index;
            }
        }

        int result = exact >= 0 ? exact : suffix >= 0 ? suffix : -1;
        if (result < 0)
        {
            result = ResolveByHash(normalized);
        }
        if (result < 0)
        {
            result = contains;
        }

        _fileCache[normalized] = result;
        return result;
    }

    private int ResolveByHash(string relativePath)
    {
        if (_archive is null)
        {
            return -1;
        }

        string withoutExtension = StripExtension(relativePath);
        string extension = Path.GetExtension(relativePath).TrimStart('.').ToLowerInvariant();
        string sourceDirectory = GetDirectory((_sourcePath ?? string.Empty).Replace('\\', '/'));

        var bases = new List<string>(3);
        if (sourceDirectory.Length > 0)
        {
            bases.Add(sourceDirectory + "/" + withoutExtension);
        }
        bases.Add(withoutExtension.TrimStart('/'));

        foreach (string candidateBase in bases)
        {
            foreach (string candidate in HashCandidates(candidateBase, extension))
            {
                var index = _archive.FindEntryByPathHash(candidate);
                if (index >= 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    /// <summary>Path string variants that the game may have hashed: package prefix kept or dropped, per extension.</summary>
    private static IEnumerable<string> HashCandidates(string withoutExtension, string extension)
    {
        string[] extensions = BuildExtensionCandidates(extension);
        foreach (string basePath in new[] { withoutExtension, DropFirstSegment(withoutExtension) })
        {
            if (basePath.Length == 0)
            {
                continue;
            }
            foreach (string candidateExtension in extensions)
            {
                yield return basePath + "." + candidateExtension;
            }
        }
    }

    private static string[] BuildExtensionCandidates(string extension)
    {
        var result = new List<string>(8);
        void Add(string value)
        {
            if (value.Length == 0)
            {
                return;
            }
            foreach (string existing in result)
            {
                if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            result.Add(value);
        }

        Add(extension);
        foreach (string known in new[] { "dds", "png", "cbk", "jpg", "jpeg", "tga", "plist", "csb" })
        {
            Add(known);
        }
        return [.. result];
    }

    private static string DropFirstSegment(string path)
    {
        int slash = path.IndexOf('/');
        return slash >= 0 ? path[(slash + 1)..] : path;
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

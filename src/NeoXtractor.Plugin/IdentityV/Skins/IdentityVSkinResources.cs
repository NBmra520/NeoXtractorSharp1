using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;
using NeoXtractor.Plugin.IdentityV.Wpk;
using NeoXtractor.Core.XmlConverter;

namespace NeoXtractor.Plugin.IdentityV.Skins;

public sealed record IdentityVSubmeshResource(string Submesh, int? MaterialSlot, string? Mtl, string? Texture)
{
    public string? Shader { get; init; }
    internal byte AlphaCutoff { get; init; }
    public IReadOnlyDictionary<string, string?>? AdditionalTextures { get; init; }
}
public sealed record IdentityVModelResources(string Gim, string? Socket, string? Mesh, string? Mtg,
    IReadOnlyList<IdentityVSubmeshResource> Submeshes);
public sealed record IdentityVSkinResourcePlan(IReadOnlyList<IdentityVModelResources> Models,
    IReadOnlyList<string> Missing, IReadOnlyList<string> MountedDependencyPackages);

/// <summary>
/// Resolves the static skin's assets using the exact Identity V WPK name index.
/// The caller owns the archive; resolving this plan does not open a GUI.
/// </summary>
public static class IdentityVSkinResources
{
    private sealed record Asset(string Path, byte[] Bytes);
    private sealed record MaterialResources(string? Mtl, string? Texture, string? Shader,
        IReadOnlyDictionary<string, string?>? AdditionalTextures, byte AlphaCutoff = 0);

    public static IdentityVSkinResourcePlan Resolve(IArchiveReader archive, string gimPath,
        CancellationToken cancellationToken = default) => ResolveCore(archive, gimPath, null, cancellationToken);

    public static IdentityVSkinResourcePlan Resolve(IArchiveReader archive, int clothId,
        CancellationToken cancellationToken = default)
    {
        if (!IdentityVSkinRecipes.TryGetByClothId(clothId, out var cloth) || cloth is null)
            throw new ArgumentException($"Unknown Identity V cloth ID: {clothId}", nameof(clothId));
        return ResolveCore(archive, cloth.GimPath, cloth.Recipe, cancellationToken);
    }

    internal static IdentityVSkinResourcePlan ResolveCore(IArchiveReader archive, string gimPath,
        IdentityVSkinRecipe? explicitRecipe, CancellationToken cancellationToken,
        Dictionary<string, byte[]>? payloads = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var models = new List<IdentityVModelResources>();
        var missing = new List<string>();
        var seen = new Dictionary<string, string?>(StringComparer.Ordinal);
        var body = Read(gimPath) ?? throw new FileNotFoundException($"GIM not found: {gimPath}");
        var root = Parse(body.Bytes);
        var recipe = explicitRecipe;
        if (recipe is null && IdentityVSkinRecipes.TryGet(body.Path, out recipe) && recipe is null)
            missing.Add("Multiple skin recipes share this model; no variant override selected.");

        AddModel(body.Path, root, null, recipe?.MaterialOverride);
        foreach (var part in recipe?.Attachments ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (root.Element("SocketObject")?.Elements().Any(x => (string?)x.Attribute("Name") == part.Socket) != true)
            {
                missing.Add($"Socket: {part.Socket}");
                continue;
            }
            if (Read(part.GimPath) is { } asset) AddModel(asset.Path, Parse(asset.Bytes), part.Socket, null);
            else missing.Add(part.GimPath);
        }

        return new IdentityVSkinResourcePlan(models.AsReadOnly(), missing.Distinct().ToArray(),
            (archive as IArchiveDependencySource)?.MountedDependencyPackages ?? []);

        Asset? Read(string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Normalize(path) is not { } key) return null;
            if (payloads is not null && payloads.TryGetValue(key, out var cached)) return new Asset(key, cached);
            if (archive.ReadResource(key, cancellationToken) is not { Length: > 0 } payload) return null;
            if (payloads is not null) payloads[key] = payload;
            return new Asset(key, payload);
        }

        Asset? Reference(string owner, string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            var path = reference.Replace('\\', '/');
            if (path.StartsWith('/') || Rooted(path)) return Read(path);
            return Read(owner[..(owner.LastIndexOf('/') + 1)] + path);
        }

        string? Presence(string? request)
        {
            if (Normalize(request) is not { } key) return null;
            if (!seen.TryGetValue(key, out var path))
                seen[key] = path = Read(key)?.Path;
            return path;
        }

        void AddModel(string path, XElement gim, string? socket, string? materialOverride)
        {
            if (gim.Name.LocalName != "NeoX") throw new InvalidDataException($"Unexpected GIM root: {path}");
            // Ghost variants often share the normal model via the NeoX root attribute.
            var explicitMesh = (string?)gim.Attribute("Mesh");
            if (string.IsNullOrWhiteSpace(explicitMesh))
                explicitMesh = (string?)gim.Element("MeshFile")?.Attribute("Path")
                    ?? (string?)gim.Element("MeshFile")?.Element("FileName")?.Attribute("Value");
            var meshRequest = string.IsNullOrWhiteSpace(explicitMesh)
                ? Path.ChangeExtension(path, ".mesh") : Join(path, explicitMesh);
            var mesh = Presence(meshRequest);
            if (mesh is null) missing.Add(meshRequest ?? $"Mesh for {path}");

            var mtgReference = materialOverride ?? (string?)gim.Element("MtgFile")?.Attribute("MtgPath");
            var mtgPath = string.IsNullOrWhiteSpace(mtgReference) ? Path.ChangeExtension(path, ".mtg") : Join(path, mtgReference);
            var mtg = Read(mtgPath);
            var group = mtg is null ? null : Parse(mtg.Bytes);
            if (mtg is null) missing.Add(mtgPath ?? $"MTG for {path}");

            var materials = new Dictionary<int, MaterialResources>();
            var rows = new List<IdentityVSubmeshResource>();
            foreach (var sub in gim.Element("SubMesh")?.Elements() ?? [])
            {
                if (!int.TryParse((string?)sub.Attribute("MtlIdx"), CultureInfo.InvariantCulture, out var slot) || slot < 0)
                {
                    rows.Add(new IdentityVSubmeshResource(sub.Name.LocalName, null, null, null));
                    continue;
                }

                if (!materials.TryGetValue(slot, out var material))
                {
                    var definition = group?.Descendants("Material_" + slot.ToString(CultureInfo.InvariantCulture))
                        .FirstOrDefault();
                    var reference = (string?)definition?.Attribute("Path");
                    var mtl = mtg is null ? null : Reference(mtg.Path, reference);
                    if (mtl is not null)
                    {
                        try
                        {
                            material = ResolveMaterial(mtl.Path, Parse(mtl.Bytes));
                        }
                        catch (XmlException)
                        {
                            missing.Add($"Invalid material XML: {mtl.Path}");
                            material = new MaterialResources(mtl.Path, null, null, null);
                        }
                    }
                    else if (mtg is not null && definition?.Element("Material") is { } inline)
                    {
                        // Inline materials resolve relative texture paths against their owning MTG.
                        material = ResolveMaterial(mtg.Path, inline) with { Mtl = null };
                    }
                    else
                    {
                        missing.Add(reference ?? $"Material {slot} for {path}");
                        material = new MaterialResources(null, null, null, null);
                    }
                    materials[slot] = material;
                }

                rows.Add(new IdentityVSubmeshResource(sub.Name.LocalName, slot, material.Mtl, material.Texture)
                    { Shader = material.Shader, AlphaCutoff = material.AlphaCutoff, AdditionalTextures = material.AdditionalTextures });
            }
            models.Add(new IdentityVModelResources(path, socket, mesh, mtg?.Path, rows.AsReadOnly()));
        }

        MaterialResources ResolveMaterial(string owner, XElement material)
        {
            var parameters = material.Descendants("ParamTable").FirstOrDefault();
            var shader = (string?)material.Descendants("Technique").FirstOrDefault()?.Attribute("TechName");
            var effect = shader?.Replace('\\', '/').Split("::", 2)[0];
            var isGem = string.Equals(Path.GetFileName(effect), "gem.fx", StringComparison.OrdinalIgnoreCase);
            var baseColor = (string?)parameters?.Element("Tex0")?.Attribute("Value");
            var texture = ReadTexture(owner, baseColor);
            if (string.IsNullOrWhiteSpace(baseColor) && !isGem)
                missing.Add($"Tex0 for {owner}");

            Dictionary<string, string?>? additional = null;
            if (isGem)
            {
                additional = new(StringComparer.Ordinal);
                foreach (var input in new[] { "TexNormal", "TexEnv", "TexRefract" })
                {
                    var value = (string?)parameters?.Element(input)?.Attribute("Value");
                    if (!string.IsNullOrWhiteSpace(value))
                        additional.Add(input, ReadTexture(owner, value));
                }
                if (additional.Count == 0 && string.IsNullOrWhiteSpace(baseColor))
                    missing.Add($"No gem shader texture inputs in {owner}");
            }
            byte cutoff = 0;
            var states = material.Descendants("RenderStates").FirstOrDefault();
            if ((string?)states?.Element("TransparentMode")?.Attribute("TransparentMode") == "3" &&
                material.Descendants("ShaderMacro").Elements().Any(x =>
                    (string?)x.Attribute("Key") == "USE_ALPHA" &&
                    (string?)x.Attribute("Val") is "TRUE" or "true" or "1"))
                byte.TryParse((string?)states.Attribute("AlphaRef"), CultureInfo.InvariantCulture, out cutoff);
            return new MaterialResources(owner, texture, shader, additional?.AsReadOnly(), cutoff);
        }

        string? ReadTexture(string owner, string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            var request = Join(owner, reference);
            var hit = Presence(request);
            if (hit is null && Path.GetExtension(request)?.ToLowerInvariant() is ".tga" or ".dds" or ".png" or ".bmp" or ".jpg" or ".jpeg")
            {
                foreach (var ext in new[] { ".astc", ".dds", ".ktx", ".png", ".pvr" })
                {
                    var candidate = Path.ChangeExtension(request, ext);
                    if (string.Equals(candidate, request, StringComparison.Ordinal)) continue;
                    hit = Presence(candidate);
                    if (hit is not null) break;
                }
            }
            if (hit is null) missing.Add(reference);
            return hit;
        }

        string Join(string owner, string reference)
        {
            var path = reference.Replace('\\', '/');
            return path.StartsWith('/') || Rooted(path) ? path : owner[..(owner.LastIndexOf('/') + 1)] + path;
        }

        bool Rooted(string path) =>
            path.StartsWith("chr/", StringComparison.Ordinal) || path.StartsWith("res/", StringComparison.Ordinal) ||
            (path.Contains('/') && archive is IdentityVWpkArchive wpk && wpk.Packages.Resolve(path).Bucket is not null);
    }

    private static string? Normalize(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var path = source.Replace('\\', '/').TrimStart('/');
        if (path.StartsWith("chr_player/", StringComparison.Ordinal))
            path = "chr/player/" + path["chr_player/".Length..];
        if (path.StartsWith("chr_boss/", StringComparison.Ordinal))
            path = "chr/boss/" + path["chr_boss/".Length..];
        var parts = new List<string>();
        foreach (var piece in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (piece == ".") continue;
            if (piece == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                if (piece.Contains(':') || piece.Contains('\0')) return null;
                parts.Add(piece);
            }
        }
        return parts.Count > 0 ? string.Join('/', parts) : null;
    }

    internal static XElement Parse(byte[] data)
    {
        if (data.AsSpan().StartsWith(CustomBinParser.Magic))
            return XElement.Parse(CustomBinXmlExporter.Convert(data));
        // Legacy XML uses both single and double quotes around the unregistered "utf8" alias.
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024,
        };
        var header = data.AsSpan(0, Math.Min(96, data.Length));
        if (header.StartsWith("<?xml"u8) &&
            (header.IndexOf("encoding=\"utf8\""u8) >= 0 || header.IndexOf("encoding='utf8'"u8) >= 0))
        {
            using var text = new StringReader(new System.Text.UTF8Encoding(false, true).GetString(data));
            using var utf8 = XmlReader.Create(text, settings);
            return XElement.Load(utf8);
        }
        using var stream = new MemoryStream(data, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        return XElement.Load(reader);
    }
}

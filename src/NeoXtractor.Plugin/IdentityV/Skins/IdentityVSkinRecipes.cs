using System.Text;
using NeoXtractor.Core.Formats;

namespace NeoXtractor.Plugin.IdentityV.Skins;

public sealed record IdentityVSkinAttachment(string GimPath, string Socket);
public sealed record IdentityVSkinRecipe(string? MaterialOverride, IReadOnlyList<IdentityVSkinAttachment> Attachments);
public sealed record IdentityVClothModel(string GimPath, IdentityVSkinRecipe Recipe);

/// <summary>Indexes skin models, material overrides and attachments by cloth ID and model path.</summary>
public static class IdentityVSkinRecipes
{
    private sealed record Catalog(Dictionary<int, IdentityVClothModel> ById,
        Dictionary<string, IdentityVSkinRecipe?> ByPath);

    private static readonly Lazy<Catalog> Recipes = new(Load);

    /// <summary>True with a null recipe means several cloth IDs use the model with different recipes.</summary>
    public static bool TryGet(string gimPath, out IdentityVSkinRecipe? recipe)
    {
        var path = gimPath.Replace('\\', '/');
        if (path.StartsWith("chr_player/", StringComparison.Ordinal))
            path = "chr/player/" + path["chr_player/".Length..];
        else if (path.StartsWith("chr_boss/", StringComparison.Ordinal))
            path = "chr/boss/" + path["chr_boss/".Length..];
        else if (path.StartsWith("dm65_", StringComparison.Ordinal))
            path = "chr/player/" + path;
        return Recipes.Value.ByPath.TryGetValue(path, out recipe);
    }

    public static bool TryGetByClothId(int clothId, out IdentityVClothModel? model) =>
        Recipes.Value.ById.TryGetValue(clothId, out model);

    internal static int[] Variants(string path) => Recipes.Value.ById
        .Where(pair => pair.Value.GimPath == path).Select(pair => pair.Key).Order().ToArray();

    private static Catalog Load()
    {
        using var resource = typeof(IdentityVSkinRecipes).Assembly
            .GetManifestResourceStream("skin_recipes.bin")
            ?? throw new InvalidDataException("Identity V skin recipes are missing.");
        var container = new byte[checked((int)resource.Length)];
        resource.ReadExactly(container);
        using var stream = new MemoryStream(NxzContainer.Decompress(container), writable: false);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("GIM1"u8))
            throw new InvalidDataException("Invalid skin recipe header.");

        var count = reader.ReadInt32();
        // Each record needs at least an ID, a string length, a material flag and a part count.
        if (count < 0 || count > (stream.Length - stream.Position) / 10)
            throw new InvalidDataException("Invalid skin recipe count.");
        var byId = new Dictionary<int, IdentityVClothModel>(count);
        for (var i = 0; i < count; i++)
        {
            var id = reader.ReadInt32();
            var path = reader.ReadString();
            var material = reader.ReadByte() switch
            {
                0 => null,
                1 => reader.ReadString(),
                _ => throw new InvalidDataException("Invalid material flag.")
            };
            var partCount = reader.ReadInt32();
            if (partCount < 0 || partCount > (stream.Length - stream.Position) / 2)
                throw new InvalidDataException("Invalid attachment count.");
            var parts = new IdentityVSkinAttachment[partCount];
            for (var j = 0; j < parts.Length; j++)
                parts[j] = new IdentityVSkinAttachment(reader.ReadString(), reader.ReadString());

            var recipe = new IdentityVSkinRecipe(material, Array.AsReadOnly(parts));
            if (path.Length == 0 || !byId.TryAdd(id, new IdentityVClothModel(path, recipe)))
                throw new InvalidDataException("Empty model path or duplicate cloth ID.");
        }
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Unexpected trailing skin recipe data.");

        var byPath = new Dictionary<string, IdentityVSkinRecipe?>(StringComparer.Ordinal);
        foreach (var model in byId.Values)
        {
            if (byPath.TryAdd(model.GimPath, model.Recipe)) continue;
            var prior = byPath[model.GimPath];
            if (prior is not null && (prior.MaterialOverride != model.Recipe.MaterialOverride ||
                !prior.Attachments.SequenceEqual(model.Recipe.Attachments)))
                byPath[model.GimPath] = null;
        }
        return new Catalog(byId, byPath);
    }
}

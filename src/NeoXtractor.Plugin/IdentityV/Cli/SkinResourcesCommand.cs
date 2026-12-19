using System.Globalization;
using System.Text.Json;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Plugin.IdentityV.Skins;
using NeoXtractor.Plugin.IdentityV.Wpk;

namespace NeoXtractor.Plugin.IdentityV.Cli;

internal sealed class SkinResourcesCommand : IGameCommand
{
    public string Name => "id5-skin-resources";
    public string Usage => "id5-skin-resources <primary.wpk|primary.idx> (<GIM path> | --cloth-id <id>) [--out <json>]";

    public int Run(IReadOnlyDictionary<string, string> options)
    {
        if (options.GetValueOrDefault("file") is not { Length: > 0 } wpk)
            throw new ArgumentException(Usage);
        var gim = options.GetValueOrDefault("arg1");
        var cloth = options.GetValueOrDefault("cloth-id");
        if (string.IsNullOrWhiteSpace(gim) == string.IsNullOrWhiteSpace(cloth))
            throw new ArgumentException(Usage);
        var clothId = 0;
        if (cloth is not null && (!int.TryParse(cloth, NumberStyles.None, CultureInfo.InvariantCulture, out clothId) || clothId <= 0))
            throw new ArgumentException("Expected a positive integer for --cloth-id.", nameof(options));

        using var opened = ArchiveFactory.Open(wpk, wpkOptions: new WpkOpenOptions
            { GameId = "identity_v", RestorePaths = true });
        if (opened is not IdentityVWpkArchive archive) throw new InvalidDataException("Select an Identity V WPK or IDX.");
        var plan = cloth is null ? IdentityVSkinResources.Resolve(archive, gim!) : IdentityVSkinResources.Resolve(archive, clothId);
        var json = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
        if (options.GetValueOrDefault("out") is { Length: > 0 } path) File.WriteAllText(path, json);
        else Console.WriteLine(json);
        return 0;
    }
}

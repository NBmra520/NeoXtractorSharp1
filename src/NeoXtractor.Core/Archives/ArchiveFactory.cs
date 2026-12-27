using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.Wpk;

namespace NeoXtractor.Core.Archives;

/// <summary>WPK settings and the game selection used for archive dispatch.</summary>
public sealed record WpkOpenOptions
{
    public bool MergeCounterpart { get; init; }
    public bool RestorePaths { get; init; }

    /// <summary>Selects the game provider and path tables. Omit to probe all archive providers.</summary>
    public string? GameId { get; init; }
}

/// <summary>Detects the container magic and opens the matching reader.</summary>
public static class ArchiveFactory
{
    private static readonly Lazy<IArchiveProvider[]> Providers = new(() =>
        GamePlugins.Capabilities<IArchiveProvider>().ToArray());

    public static IEnumerable<string> PluginFileExtensions =>
        Providers.Value.SelectMany(provider => provider.FileExtensions).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extensions contributed by the plugin of one game. An unknown or missing
    /// game id yields nothing, so a dialog never offers another game's formats.
    /// Use <see cref="PluginFileExtensions"/> when every installed plugin is wanted.
    /// </summary>
    public static IReadOnlyList<string> PluginFileExtensionsFor(string? gameId)
    {
        if (string.IsNullOrEmpty(gameId))
        {
            return [];
        }
        return GamePlugins.Get(gameId)?.GetCapability<IArchiveProvider>() is { } provider
            ? provider.FileExtensions.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
    }

    public static IArchiveReader Open(string path, NpkReadOptions? options = null,
        WpkOpenOptions? wpkOptions = null)
    {
        var plugin = wpkOptions?.GameId is { Length: > 0 } id ? GamePlugins.Get(id) : null;
        if (Directory.Exists(path))
        {
            if (plugin?.GetCapability<IArchiveSourcePolicy>() is { AllowLooseFolder: false })
                throw new InvalidDataException($"{plugin.DisplayName} does not open loose resource folders.");
            return plugin?.GetCapability<IFolderArchiveProvider>() is { } folder
                ? folder.OpenFolder(path)
                : new FolderArchiveReader(path, plugin?.GetCapability<ILooseFileDecoder>());
        }

        Span<byte> magic = stackalloc byte[4];
        using (var probe = SharedFile.OpenRead(path))
        {
            magic = magic[..probe.ReadAtLeast(magic, magic.Length, false)];
        }

        if (magic.SequenceEqual("NXPK"u8) || magic.SequenceEqual("EXPK"u8))
        {
            return new NpkFile(path, options, plugin?.GetCapability<INpkExtensionFactory>()?.Create(path));
        }

        if (magic.SequenceEqual(WpkConstants.IdxMagic) || magic.SequenceEqual(WpkConstants.WpkMagic))
        {
            var wpk = wpkOptions ?? new WpkOpenOptions();
            if (plugin?.GetCapability<IWpkArchiveProvider>() is { } provider)
            {
                return magic.SequenceEqual(WpkConstants.IdxMagic)
                    ? provider.OpenIdx(path, wpk) : provider.OpenWpk(path, wpk);
            }
            return new IdxWpkFile(path, wpk.MergeCounterpart, wpk.RestorePaths, wpk.GameId);
        }

        if (string.IsNullOrEmpty(wpkOptions?.GameId) || plugin?.ProbeAllArchiveProviders == true)
        {
            foreach (var provider in Providers.Value)
            {
                if (provider.TryOpen(path, magic) is { } archive)
                {
                    return archive;
                }
            }
        }
        else if (plugin?.GetCapability<IArchiveProvider>()?.TryOpen(path, magic) is { } selected)
        {
            return selected;
        }

        if (plugin?.GetCapability<ILooseFileDecoder>() is { } decoder && decoder.CanOpenFile(magic))
        {
            return new FolderArchiveReader(new FileInfo(path), decoder);
        }

        throw new InvalidDataException($"Unsupported archive: {path} (magic {Convert.ToHexString(magic)})");
    }
}

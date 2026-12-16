using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core.Mapping;

/// <summary>Resolves the mapping capability owned by a game plugin.</summary>
public static class PathMapping
{
    /// <summary>Only an unspecified game can use the default mapping.</summary>
    public static IGameMappingSupport? ForGame(string? gameId) =>
        string.IsNullOrEmpty(gameId)
            ? GamePlugins.Capabilities<IGameMappingSupport>().FirstOrDefault()
            : GamePlugins.Get(gameId)?.GetCapability<IGameMappingSupport>();
}

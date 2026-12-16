using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core.Mapping;

/// <summary>Resolves the mapping capability owned by a game plugin.</summary>
public static class PathMapping
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, IGameMappingSupport> Legacy = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default implementation for a package opened without a game selection.</summary>
    public static IGameMappingSupport? Support
    {
        get
        {
            if (GamePlugin.Initializing is { } current)
            {
                return current.GetCapability<IGameMappingSupport>();
            }
            foreach (var plugin in GamePlugins.Installed)
            {
                if (plugin.GetCapability<IGameMappingSupport>() is { } mapping)
                {
                    return mapping;
                }
            }
            lock (Gate)
            {
                return Legacy.Values.FirstOrDefault();
            }
        }
    }

    /// <summary>Compatibility entry point for older plugins and standalone hosts.</summary>
    public static void Register(string gameId, IGameMappingSupport support)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(support);
        if (GamePlugin.TryRegisterDuringInitialization(gameId, support))
        {
            return;
        }
        lock (Gate)
        {
            Legacy[gameId] = support;
        }
    }

    /// <summary>Only an unspecified game can use the default mapping.</summary>
    public static IGameMappingSupport? ForGame(string? gameId)
    {
        if (string.IsNullOrEmpty(gameId))
        {
            return Support;
        }
        if (GamePlugin.Initializing is { } current)
        {
            return string.Equals(current.GameId, gameId, StringComparison.OrdinalIgnoreCase)
                ? current.GetCapability<IGameMappingSupport>()
                : null;
        }
        if (GamePlugins.Get(gameId)?.GetCapability<IGameMappingSupport>() is { } mapping)
        {
            return mapping;
        }
        lock (Gate)
        {
            return Legacy.GetValueOrDefault(gameId);
        }
    }

    /// <summary>Legacy lookup with fallback. Archive readers use <see cref="ForGame"/>.</summary>
    public static IGameMappingSupport? Resolve(string? gameId) => ForGame(gameId) ?? Support;
}

using System.Reflection;
using McMaster.NETCore.Plugins;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Plugins;

/// <summary>
/// Discovers <see cref="GamePlugin"/> implementations. Assemblies named
/// <c>NeoXtractor.Plugin.*</c> are picked up from the application directory and
/// from <c>plugins/</c>, so a game type can be added by dropping a DLL next to
/// the executable.
/// </summary>
public static class GamePlugins
{
    public const string AssemblyPrefix = "NeoXtractor.Plugin.";

    /// <summary>Suffix of desktop companion assemblies, which Core never loads.</summary>
    public const string UiSuffix = ".Ui";

    public const string PluginFolderName = "plugins";

    private static readonly Lazy<PluginCatalog> Cached = new(Discover);
    private static readonly List<PluginLoader> Loaders = [];

    private sealed record PluginCatalog(IReadOnlyList<GamePlugin> Plugins, IReadOnlyDictionary<string, GamePlugin> ById);

    /// <summary>
    /// Types the host shares with plugins instead of loading a second copy.
    /// Hosts that expose UI must add their UI framework types before the first
    /// discovery, otherwise plugin windows would use a different Window type.
    /// </summary>
    public static Type[] SharedTypes { get; set; } = [typeof(GamePlugin)];

    /// <summary>Every installed plugin, ordered by <see cref="GamePlugin.GameId"/>.</summary>
    public static IReadOnlyList<GamePlugin> Installed => Cached.Value.Plugins;

    /// <summary>Enumerates registered services in game ID order for cross-game discovery.</summary>
    public static IEnumerable<T> Capabilities<T>() where T : class =>
        Installed.Select(plugin => plugin.GetCapability<T>()).OfType<T>();

    /// <summary>Creates one config per installed plugin.</summary>
    public static IReadOnlyList<GameConfig> CreateConfigs()
    {
        var configs = new List<GameConfig>();
        foreach (var plugin in Installed)
        {
            try
            {
                var config = plugin.CreateConfig();
                if (string.IsNullOrWhiteSpace(config.Name))
                {
                    config.Name = plugin.DisplayName;
                }
                config.GameId ??= plugin.GameId;
                configs.Add(config);
            }
            catch (Exception exception)
            {
                Log.Error($"Failed to build config for game plugin {plugin.GetType().FullName}: {exception.Message}");
            }
        }
        return configs;
    }

    public static GamePlugin? Get(string gameId) =>
        gameId is null ? null : Cached.Value.ById.GetValueOrDefault(gameId);

    private static PluginCatalog Discover()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(IsPluginAssembly)
            .OrderBy(assembly => assembly.FullName, StringComparer.Ordinal)
            .ToList();
        var sharedTypes = SharedTypes;

        foreach (var directory in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, PluginFolderName) })
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var search = directory == AppContext.BaseDirectory
                ? SearchOption.TopDirectoryOnly
                : SearchOption.AllDirectories;
            string[] files;
            try
            {
                files = Directory.GetFiles(directory, $"{AssemblyPrefix}*.dll", search);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"Failed to enumerate game plugins in {directory}: {exception.Message}");
                continue;
            }

            foreach (var path in files.OrderBy(path => path, StringComparer.Ordinal))
            {
                if (Path.GetFileNameWithoutExtension(path)
                    .EndsWith(UiSuffix, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var name = AssemblyName.GetAssemblyName(path);
                    if (assemblies.Any(assembly => AssemblyName.ReferenceMatchesDefinition(assembly.GetName(), name)))
                    {
                        continue;
                    }

                    // PluginLoader keeps the plugin's own dependencies isolated
                    // while sharing the host's Core types.
                    var loader = PluginLoader.CreateFromAssemblyFile(
                        Path.GetFullPath(path),
                        sharedTypes: sharedTypes,
                        configure: config => config.PreferSharedTypes = true);
                    Loaders.Add(loader);
                    assemblies.Add(loader.LoadDefaultAssembly());
                }
                catch (Exception exception)
                {
                    Log.Error($"Failed to load game plugin {path}: {exception.Message}");
                }
            }
        }

        var plugins = new Dictionary<string, GamePlugin>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies)
        {
            foreach (var type in GetTypes(assembly).OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                if (type.IsAbstract || type.ContainsGenericParameters || !typeof(GamePlugin).IsAssignableFrom(type))
                {
                    continue;
                }
                if (type.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }

                try
                {
                    // The CLR can load an old override after its base property has been removed.
                    var obsolete = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(property => property.GetMethod is { IsVirtual: true } &&
                            property.Name is "ArchiveProvider" or "LooseFileDecoder" or "NpkExtension"
                                or "MeshParser" or "SelfTest" or "Commands");
                    if (obsolete is not null)
                    {
                        Log.Warning($"Ignoring game plugin {type.FullName}. Replace {obsolete.Name} with RegisterCapability<T> and rebuild.");
                        continue;
                    }

                    if (Activator.CreateInstance(type) is GamePlugin plugin)
                    {
                        var gameId = plugin.GameId;
                        if (string.IsNullOrWhiteSpace(gameId))
                        {
                            Log.Warning($"Ignoring game plugin {type.FullName} with a missing game id.");
                        }
                        else if (!plugins.TryAdd(gameId, plugin))
                        {
                            Log.Warning($"Duplicate game plugin {gameId} ignored ({type.FullName}).");
                        }
                    }
                }
                catch (Exception exception)
                {
                    Log.Error($"Failed to create game plugin {type.FullName}: {exception.Message}");
                }
            }
        }

        var initialized = new Dictionary<string, GamePlugin>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gameId, plugin) in plugins.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            try
            {
                plugin.InitializeAndSeal();
                CheckExplicitRegistration<IFolderArchiveProvider>(plugin);
                CheckExplicitRegistration<IWwiseMediaNames>(plugin);
                initialized.Add(gameId, plugin);
            }
            catch (Exception exception)
            {
                Log.Error($"Failed to initialize game plugin {gameId}: {exception.Message}");
            }
        }

        Log.Info($"Game plugins: {string.Join(", ", initialized.Keys)}");
        return new PluginCatalog(Array.AsReadOnly(initialized.Values.ToArray()), initialized);
    }

    // Older hosts dispatched folder and audio services by casting the plugin directly.
    private static void CheckExplicitRegistration<T>(GamePlugin plugin) where T : class
    {
        if (plugin is T && plugin.GetCapability<T>() is null)
        {
            throw new InvalidOperationException($"Register {typeof(T).Name} explicitly with RegisterCapability<T> and rebuild.");
        }
    }

    /// <summary>
    /// Game plugins only; <c>*.Ui.dll</c> companions are loaded by the desktop
    /// host so a command-line host never pulls in the UI framework.
    /// </summary>
    private static bool IsPluginAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return !assembly.IsDynamic &&
               name?.StartsWith(AssemblyPrefix, StringComparison.Ordinal) == true &&
               !name.EndsWith(UiSuffix, StringComparison.Ordinal);
    }

    private static IEnumerable<Type> GetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>();
        }
    }
}

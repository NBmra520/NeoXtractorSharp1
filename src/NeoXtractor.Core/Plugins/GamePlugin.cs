using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Npk;

namespace NeoXtractor.Core.Plugins;

/// <summary>
/// Base class for a game plugin. Each <c>NeoXtractor.Plugin.&lt;GameId&gt;</c>
/// assembly contributes one definition describing that game's read options and
/// naming rules.
/// </summary>
public abstract class GamePlugin
{
    private readonly Dictionary<Type, object> _capabilities = [];
    private bool _sealed;

    /// <summary>Register one shared implementation per contract during construction or initialization.</summary>
    protected void RegisterCapability<T>(T implementation) where T : class
    {
        ArgumentNullException.ThrowIfNull(implementation);
        if (_sealed)
        {
            throw new InvalidOperationException("Plugin registration has finished.");
        }
        if (!_capabilities.TryAdd(typeof(T), implementation))
        {
            throw new InvalidOperationException($"Duplicate capability {typeof(T).Name} for {GetType().Name}.");
        }
    }

    internal void SealCapabilities() => _sealed = true;

    /// <summary>Explicit registrations take precedence over interfaces implemented by the plugin itself.</summary>
    public T? GetCapability<T>() where T : class =>
        _capabilities.TryGetValue(typeof(T), out var value) ? (T)value : this as T;

    /// <summary>Stable identifier, such as <c>identity_v</c>.</summary>
    public abstract string GameId { get; }

    /// <summary>Name shown in the config picker.</summary>
    public virtual string DisplayName => GameId;

    /// <summary>Builds the runtime config for this game.</summary>
    public abstract GameConfig CreateConfig();

    /// <summary>Called once after the plugin is instantiated; registers its services.</summary>
    public virtual void Initialize()
    {
    }

    /// <summary>Generic profiles can opt into discovery across installed archive providers.</summary>
    public virtual bool ProbeAllArchiveProviders => false;

    public virtual IArchiveProvider? ArchiveProvider => GetCapability<IArchiveProvider>();

    public virtual ILooseFileDecoder? LooseFileDecoder => GetCapability<ILooseFileDecoder>();

    public virtual INpkExtension? NpkExtension => GetCapability<INpkExtension>();

    public virtual IMeshParser? MeshParser => GetCapability<IMeshParser>();

    /// <summary>Extra CLI commands the host should dispatch to this plugin.</summary>
    public virtual IReadOnlyList<IGameCommand> Commands => [];

    /// <summary>Regression vectors contributed to <c>selftest</c>, when any.</summary>
    public virtual IGameSelfTest? SelfTest => GetCapability<IGameSelfTest>();
}

namespace NeoXtractor.Core.Plugins;

/// <summary>Defines one game profile and the services it explicitly registers with the host.</summary>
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

    internal void InitializeAndSeal()
    {
        Initialize();
        _sealed = true;
    }

    /// <summary>Returns the service registered for this exact contract, or null when absent.</summary>
    public T? GetCapability<T>() where T : class => _capabilities.GetValueOrDefault(typeof(T)) as T;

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
}

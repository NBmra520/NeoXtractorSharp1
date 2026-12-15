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

    public virtual IArchiveProvider? ArchiveProvider => null;

    public virtual ILooseFileDecoder? LooseFileDecoder => null;

    public virtual INpkExtension? NpkExtension => null;

    public virtual IMeshParser? MeshParser => null;

    /// <summary>Extra CLI commands the host should dispatch to this plugin.</summary>
    public virtual IReadOnlyList<IGameCommand> Commands => [];

    /// <summary>Regression vectors contributed to <c>selftest</c>, when any.</summary>
    public virtual IGameSelfTest? SelfTest => null;
}

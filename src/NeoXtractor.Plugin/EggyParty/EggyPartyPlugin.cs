using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Plugin.EggyParty.Mesh;
using NeoXtractor.Plugin.EggyParty.Npk;
using NeoXtractor.Plugin.EggyParty.Patch;

namespace NeoXtractor.Plugin.EggyParty;

public sealed class EggyPartyPlugin : GamePlugin
{
    public EggyPartyPlugin()
    {
        RegisterCapability<IArchiveProvider>(new PatchArchiveProvider());
        RegisterCapability<INpkExtension>(new EggyPartyNpkExtension());
        RegisterCapability<IMeshParser>(new EggyPartyMeshParser());
        RegisterCapability<IGameSelfTest>(new EggyPartySelfTest());
    }

    internal const string Id = "eggyparty";
    public override string GameId => Id;
    public override string DisplayName => "EggyParty";

    public override GameConfig CreateConfig() => new() { GameId = GameId, Name = DisplayName };

    public override IReadOnlyList<IGameCommand> Commands { get; } = [new ScriptPathsCommand()];
}

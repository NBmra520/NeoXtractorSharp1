using NeoXtractor.Core;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Plugin.IdentityV.Mesh;

namespace NeoXtractor.Plugin.IdentityV;

public sealed class IdentityVPlugin : GamePlugin
{
    public IdentityVPlugin()
    {
        RegisterCapability<IMeshParser>(new Id5FloatMeshParser());
        RegisterCapability<IGameSelfTest>(new IdentityVSelfTest());
    }

    public override string GameId => "identity_v";

    public override string DisplayName => "Identity V";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
        WwiseEventMap = true,
    };

    public override void Initialize() => PathMapping.Register(GameId, new IdentityVPathMapping());

    public override IReadOnlyList<IGameCommand> Commands =>
    [
        new Cli.PathIndexCommand(),
        new Cli.WwiseIndexCommand(),
    ];
}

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
        RegisterCapability<IGameMappingSupport>(new IdentityVPathMapping());
        RegisterCapability<IMeshParser>(new Id5FloatMeshParser());
        RegisterCapability<IGameSelfTest>(new IdentityVSelfTest());
        RegisterCapability<IReadOnlyList<IGameCommand>>([new Cli.PathIndexCommand(), new Cli.WwiseIndexCommand()]);
    }

    public override string GameId => "identity_v";

    public override string DisplayName => "Identity V";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
        WwiseEventMap = true,
    };
}

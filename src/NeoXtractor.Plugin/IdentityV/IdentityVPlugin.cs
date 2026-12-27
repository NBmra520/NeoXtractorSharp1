using NeoXtractor.Core;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Core.Archives;
using NeoXtractor.Plugin.IdentityV.Wpk;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Plugin.IdentityV.Mesh;

namespace NeoXtractor.Plugin.IdentityV;

public sealed class IdentityVPlugin : GamePlugin
{
    public IdentityVPlugin()
    {
        RegisterCapability<IGameMappingSupport>(new IdentityVPathMapping());
        var wpk = new IdentityVWpkProvider();
        RegisterCapability<IWpkArchiveProvider>(wpk);
        RegisterCapability<IArchiveSourcePolicy>(wpk);
        RegisterCapability<IGimPreviewProvider>(new Skins.IdentityVGimPreview());
        RegisterCapability<IMeshParser>(new Id5FloatMeshParser());
        RegisterCapability<IGameSelfTest>(new IdentityVSelfTest());
        RegisterCapability<IReadOnlyList<IGameCommand>>([new Cli.PathIndexCommand(), new Cli.WwiseIndexCommand(), new Cli.SkinResourcesCommand()]);
    }

    public override string GameId => "identity_v";

    public override string DisplayName => "Identity V";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
        WwiseEventMap = true,
    };
}

using NeoXtractor.Core;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.Generic;

public sealed class GenericPlugin : GamePlugin
{
    public override string GameId => "generic";

    public override bool ProbeAllArchiveProviders => true;

    public override string DisplayName => "Generic";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
    };
}

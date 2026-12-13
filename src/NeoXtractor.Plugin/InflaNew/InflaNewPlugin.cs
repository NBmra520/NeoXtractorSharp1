using NeoXtractor.Core;
using NeoXtractor.Core.Npk;

namespace NeoXtractor.Plugin.InflaNew;

public sealed class InflaNewPlugin : InflaPlugin
{
    public override string GameId => "infla_new";

    public override string DisplayName => "Infinite Lagrange - Mobile";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
        ReadOptions = new NpkReadOptions { DecryptionKey = 83, InfoSize = 28 },
    };
}

public sealed class InflaPcPlugin : InflaPlugin
{
    public override string GameId => "infla_pc";

    public override string DisplayName => "Infinite Lagrange - PC";

    public override GameConfig CreateConfig() => new()
    {
        Name = DisplayName,
        ReadOptions = new NpkReadOptions { DecryptionKey = 144, InfoSize = 28 },
    };
}

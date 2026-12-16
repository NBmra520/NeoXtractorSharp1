using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.InflaNew;

public sealed class InflaResPlugin : InflaPlugin, IFolderArchiveProvider
{
    public InflaResPlugin()
    {
        RegisterCapability<IFolderArchiveProvider>(this);
    }

    public override string GameId => "infla_res";
    public override string DisplayName => "Infinite Lagrange - Res";
    public override GameConfig CreateConfig() => new() { Name = DisplayName };

    public IArchiveReader OpenFolder(string path) =>
        new FolderArchiveReader(path, GetCapability<ILooseFileDecoder>(), "G86 Res");
}

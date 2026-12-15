using NeoXtractor.Core;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Plugin.InflaNew;

public sealed class InflaResPlugin : InflaPlugin, IFolderArchiveProvider
{
    public override string GameId => "infla_res";
    public override string DisplayName => "Infinite Lagrange - Res";
    public override GameConfig CreateConfig() => new() { Name = DisplayName };
    public IArchiveReader OpenFolder(string path) => new FolderArchiveReader(path, LooseFileDecoder, "G86 Res");
}

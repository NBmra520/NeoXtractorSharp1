using NeoXtractor.Core.Archives;

namespace NeoXtractor.Plugin.IdentityV.Wpk;

internal sealed class IdentityVWpkProvider : IWpkArchiveProvider, IArchiveSourcePolicy
{
    public bool AllowLooseFolder => false;

    public IArchiveReader OpenIdx(string path, WpkOpenOptions options) =>
        new IdentityVWpkArchive(path, options.RestorePaths, options.MergeCounterpart);

    public IArchiveReader OpenWpk(string path, WpkOpenOptions options) =>
        new IdentityVWpkArchive(path, options.RestorePaths);
}

namespace NeoXtractor.Core.Archives;

/// <summary>Allows the explicitly selected game plugin to handle a WPK or its IDX catalog.</summary>
public interface IWpkArchiveProvider
{
    IArchiveReader OpenIdx(string path, WpkOpenOptions options);
    IArchiveReader OpenWpk(string path, WpkOpenOptions options);
}

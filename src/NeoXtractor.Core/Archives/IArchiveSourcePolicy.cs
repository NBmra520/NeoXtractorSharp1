namespace NeoXtractor.Core.Archives;

/// <summary>Optional limits on source types accepted by the selected game plugin.</summary>
public interface IArchiveSourcePolicy
{
    bool AllowLooseFolder { get; }
}

using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Mapping;

/// <summary>An archive that can restore its indexed resource paths using a game mapping.</summary>
public interface IPathMappedArchive : IArchiveIndexEditor
{
    string? IndexPath { get; }
    string? GameId { get; }
    IGameMappingSupport? Mapping => PathMapping.ForGame(GameId);
    int ApplyPathMapping(IReadOnlyList<string>? tablePaths = null, string? pathIndexPath = null);
}

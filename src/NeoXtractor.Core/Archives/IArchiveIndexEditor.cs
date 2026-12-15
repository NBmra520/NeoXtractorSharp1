namespace NeoXtractor.Core.Archives;

/// <summary>A reader whose indexed names and entry order can be changed by an archive workflow.</summary>
public interface IArchiveIndexEditor : IIndexedArchiveReader
{
    /// <summary>Updates the indexed name and any cached entry. Returns whether the name changed.</summary>
    bool RenameEntry(int index, string name);

    /// <summary>Replaces the visible index using source rows and newly synthesized payloads.</summary>
    void ReplaceIndex(IReadOnlyList<ArchiveIndexItem> rows);
}

/// <summary>A retained source row with an optional cached value, or a new synthetic entry.</summary>
/// <param name="SourceIndex">Original row number, or null for a new synthetic entry.</param>
/// <param name="Entry">Decoded value to retain, required for new synthetic entries.</param>
public readonly record struct ArchiveIndexItem(int? SourceIndex, ArchiveEntry? Entry);

using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Plugins;

public interface ILooseFileDecoder
{
    bool CanDecodeConcurrently => false;

    /// <summary>Checks the file prefix for single-file opens. Folder enumeration is unaffected.</summary>
    bool CanOpenFile(ReadOnlySpan<byte> magic) => true;

    /// <summary>Leave source intact for raw export. Return null to keep the original file.</summary>
    LooseFileResult? Decode(string relativePath, byte[] source);
}

/// <summary>A null extension requests detection from the decoded payload.</summary>
public sealed record LooseFileResult(byte[] Data, string? Extension,
    ArchiveEntryDataFlags Flags, IReadOnlyList<string> UnwrapLayers);

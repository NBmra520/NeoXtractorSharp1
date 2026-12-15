namespace NeoXtractor.Core.Archives;

/// <summary>Reads original export bytes and name without decoding or updating the decoded cache.</summary>
public interface IRawEntrySource
{
    ArchiveEntry ReadRaw(int index);
}

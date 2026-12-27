using System.Buffers.Binary;

namespace NeoXtractor.Core.Audio.Wwise;

/// <summary>Wwise sound bank (.bnk) reader shared by every game (core/wem/bnk.py).</summary>
public static class BnkContainer
{
    public static List<(uint ShortId, byte[] Wem)> ExtractWemMedia(byte[] bankData) =>
        MediaRanges(bankData).Select(range => (range.ShortId, bankData[range.Offset..(range.Offset + range.Length)])).ToList();

    public static IReadOnlyList<uint> MediaIds(byte[] bankData) =>
        MediaRanges(bankData).Select(range => range.ShortId).ToArray();

    public static byte[]? ReadMedia(byte[] bankData, uint shortId)
    {
        var matches = MediaRanges(bankData).Where(range => range.ShortId == shortId).Take(2).ToArray();
        return matches.Length == 1 ? bankData[matches[0].Offset..(matches[0].Offset + matches[0].Length)] : null;
    }

    private static List<(uint ShortId, int Offset, int Length)> MediaRanges(byte[] bankData)
    {
        var media = new List<(uint, int, int)>();
        if (bankData.Length < 8 || !bankData.AsSpan(0, 4).SequenceEqual("BKHD"u8)) return media;
        (int Offset, int Size)? didx = null;
        (int Offset, int Size)? dataChunk = null;
        var offset = 0;
        while (offset <= bankData.Length - 8)
        {
            var tag = bankData.AsSpan(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bankData.AsSpan(offset + 4, 4));
            var payload = offset + 8;
            if (size > bankData.Length - payload) throw new InvalidDataException("Truncated Wwise BNK chunk.");
            if (tag.SequenceEqual("DIDX"u8) && size >= 12) didx = (payload, (int)size);
            else if (tag.SequenceEqual("DATA"u8)) dataChunk = (payload, (int)size);
            offset = payload + (int)size;
        }
        if (didx is null || dataChunk is null) return media;
        var (dataStart, dataSize) = dataChunk.Value;
        for (var index = 0; index < didx.Value.Size / 12; index++)
        {
            var record = didx.Value.Offset + 12 * index;
            var shortId = BinaryPrimitives.ReadUInt32LittleEndian(bankData.AsSpan(record, 4));
            var relOffset = BinaryPrimitives.ReadUInt32LittleEndian(bankData.AsSpan(record + 4, 4));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bankData.AsSpan(record + 8, 4));
            if (length == 0 || (long)relOffset + length > dataSize) continue;
            media.Add((shortId, dataStart + (int)relOffset, (int)length));
        }
        return media;
    }

    /// <summary>Lists and extracts the embedded WEM payloads of a BNK file.</summary>
    public sealed class Bnk
    {
        public Bnk(byte[] data)
        {
            Files = ExtractWemMedia(data)
                .Select(entry => (entry.ShortId.ToString(), entry.Wem))
                .ToList();
        }

        public List<(string FileId, byte[] Content)> Files { get; }

        public List<string> ListFiles() => Files.Select(f => f.FileId).ToList();

        public byte[]? GetFileContent(string fileId)
        {
            foreach (var (embeddedId, content) in Files)
            {
                if (embeddedId == fileId)
                {
                    return content;
                }
            }
            return null;
        }
    }
}

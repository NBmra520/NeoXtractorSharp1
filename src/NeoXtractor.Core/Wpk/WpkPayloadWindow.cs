using System.Buffers;
using System.Buffers.Binary;

namespace NeoXtractor.Core.Wpk;

/// <summary>The resolved payload plus how it was found (core/wpk/payload_window.py).</summary>
public sealed record PayloadWindow(byte[] Payload, int HdrSize, string Source);

/// <summary>
/// Locate where an IDX entry's payload really starts inside its resource.
/// The window is resolved from the bytes, never from the record size.
/// </summary>
public static class WpkPayloadWindow
{
    public const int MaxWrapperHeader = 0x100;
    public const int EmbeddedSizeOff = 0x20;
    public const int EmbeddedHdrOff = 0x24;

    private static readonly byte[][] Stage1Tags = ["PC"u8.ToArray(), "AC"u8.ToArray(), "XC"u8.ToArray()];

    private static bool IsStage1Tag(ReadOnlySpan<byte> head)
    {
        if (head.Length < 2)
        {
            return false;
        }
        foreach (var tag in Stage1Tags)
        {
            if (head[..2].SequenceEqual(tag))
            {
                return true;
            }
        }
        return false;
    }

    // Keep small records to one read. Large records probe only the header before reading the selected range.
    internal static PayloadWindow Read(FileStream file, long offset, long payloadSize, long hdrSize, string name)
    {
        const int maxPrefetch = 1 << 20;
        var size = Math.Max(payloadSize + hdrSize, WpkConstants.MinEmbeddedHeaderSize);
        var length = size <= maxPrefetch ? (int)size : WpkConstants.MinEmbeddedHeaderSize;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var read = ReadInto(file, offset, buffer.AsSpan(0, length));
            if (read == 0)
            {
                throw new FileNotFoundException($"{name}: resource is missing or located in a different resource pack");
            }

            return Resolve((position, count) =>
            {
                var start = position - offset;
                if (start >= 0 && count >= 0 && count <= read - start)
                {
                    return buffer.AsSpan((int)start, count).ToArray();
                }
                if (count <= 0 || position < 0 || position >= file.Length)
                {
                    return [];
                }
                var data = GC.AllocateUninitializedArray<byte>((int)Math.Min(count, file.Length - position));
                var actual = ReadInto(file, position, data);
                return actual == data.Length ? data : data[..actual];
            }, offset, payloadSize, hdrSize);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int ReadInto(FileStream file, long offset, Span<byte> destination)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var count = RandomAccess.Read(file.SafeFileHandle, destination[read..], offset + read);
            if (count == 0)
            {
                break;
            }
            read += count;
        }
        return read;
    }

    public static PayloadWindow Resolve(Func<long, int, byte[]> read, long fileOffset, long payloadSize, long hdrSize)
    {
        byte[] Take(long offset, long length) => length <= 0 ? [] : read(fileOffset + offset, (int)length);

        var head = Take(0, WpkConstants.MinEmbeddedHeaderSize);
        if (head.Length >= WpkConstants.MinEmbeddedHeaderSize
            && head.AsSpan(0, 4).SequenceEqual(WpkConstants.EmbeddedMagic))
        {
            var innerHdr = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(EmbeddedHdrOff, 2));
            var innerSize = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(EmbeddedSizeOff, 4));
            if (innerHdr is >= 8 and <= MaxWrapperHeader)
            {
                var size = innerSize != 0 ? innerSize : (uint)payloadSize;
                var body = Take(innerHdr, size);
                if (body.Length == size)
                {
                    return new PayloadWindow(body, innerHdr, "embedded");
                }
            }
        }

        var bare = Take(0, payloadSize);
        if (IsStage1Tag(bare))
        {
            return new PayloadWindow(bare, 0, "bare");
        }

        if (hdrSize != 0)
        {
            var shifted = Take(hdrSize, payloadSize);
            if (IsStage1Tag(shifted))
            {
                return new PayloadWindow(shifted, (int)hdrSize, "record_hdr");
            }
        }

        // Unknown layout: keep the raw window so detection/logging can report it.
        return new PayloadWindow(bare, 0, "fallback");
    }
}

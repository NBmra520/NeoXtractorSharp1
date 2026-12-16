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
    internal static void Read(FileStream file, long offset, long payloadSize, long hdrSize, string name,
        Action<ReadOnlySpan<byte>> consume)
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

            // An embedded body that fits in the prefetch can be consumed before returning the buffer.
            var available = buffer.AsSpan(0, read);
            if (EmbeddedRange(available, payloadSize) is { } range && range.Size <= read - range.Header)
            {
                consume(available.Slice(range.Header, (int)range.Size));
                return;
            }

            var window = Resolve((position, count) =>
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
            consume(window.Payload);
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

    private static (int Header, long Size)? EmbeddedRange(ReadOnlySpan<byte> head, long payloadSize)
    {
        if (head.Length < WpkConstants.MinEmbeddedHeaderSize || !head.StartsWith(WpkConstants.EmbeddedMagic))
        {
            return null;
        }
        var header = BinaryPrimitives.ReadUInt16LittleEndian(head[EmbeddedHdrOff..]);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(head[EmbeddedSizeOff..]);
        return header is >= 8 and <= MaxWrapperHeader ? (header, size == 0 ? (uint)payloadSize : size) : null;
    }

    public static PayloadWindow Resolve(Func<long, int, byte[]> read, long fileOffset, long payloadSize, long hdrSize)
    {
        byte[] Take(long offset, long length) => length <= 0 ? [] : read(fileOffset + offset, (int)length);

        var head = Take(0, WpkConstants.MinEmbeddedHeaderSize);
        if (EmbeddedRange(head, payloadSize) is { } range)
        {
            var body = Take(range.Header, range.Size);
            if (body.Length == range.Size)
            {
                return new PayloadWindow(body, range.Header, "embedded");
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

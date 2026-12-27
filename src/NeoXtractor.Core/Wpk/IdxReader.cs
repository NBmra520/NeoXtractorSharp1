using System.Buffers.Binary;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Wpk;

/// <summary>IDX-specific parsing helpers (core/wpk/idx_reader.py).</summary>
public static class IdxReader
{
    public static int ReadHeader(Stream file)
    {
        Span<byte> magic = stackalloc byte[4];
        file.ReadExactly(magic);
        if (!magic.SequenceEqual(WpkConstants.IdxMagic))
        {
            throw new InvalidDataException("Not a valid WPKS (.idx) file");
        }

        file.Seek(0x0C, SeekOrigin.Begin);
        var count = (int)BinaryReaderEx.ReadUInt32(file);
        Log.Info("Archive type: WPKS (.idx)");
        Log.Info($"Entry count: {count}");
        return count;
    }

    /// <summary>Pick the IDX record size (36 or 28 bytes) from the file size and trailer.</summary>
    public static int DetectIdxRecSize(Stream file, int fileCount)
    {
        var total = file.Length;
        var compactBody = WpkConstants.IdxHeadSize + (long)fileCount * WpkConstants.IdxRecSizeCompact;

        // Compact indexes may append the header marker followed by one u32 per entry.
        // Check the marker before the legacy sizes: a one-entry index has the same length as a 36-byte record.
        if (fileCount > 0 && total == compactBody + sizeof(uint) * (fileCount + 1L) &&
            HasCompactTrailerMarker(file, compactBody))
        {
            return WpkConstants.IdxRecSizeCompact;
        }

        foreach (var recSize in new[] { WpkConstants.IdxRecSize, WpkConstants.IdxRecSizeCompact })
        {
            var body = WpkConstants.IdxHeadSize + (long)fileCount * recSize;
            if (total == body || total == body + 4)
            {
                return recSize;
            }
        }
        return WpkConstants.IdxRecSize;
    }

    private static bool HasCompactTrailerMarker(Stream file, long trailerOffset)
    {
        var position = file.Position;
        try
        {
            file.Seek(sizeof(uint), SeekOrigin.Begin);
            var marker = BinaryReaderEx.ReadUInt32(file);
            file.Seek(trailerOffset, SeekOrigin.Begin);
            return marker != 0 && BinaryReaderEx.ReadUInt32(file) == marker;
        }
        finally
        {
            file.Position = position;
        }
    }

    /// <summary>
    /// Return (rawHash, pkgId, fileOffset, payloadSize, hdrSize).
    /// The trailing u16 means different things per generation, so callers must
    /// resolve the payload window from the bytes (see WpkPayloadWindow).
    /// </summary>
    public static (byte[] RawHash, uint PkgId, uint FileOffset, uint PayloadSize, ushort HdrSize) ParseIdxRecord(
        byte[] rec, int recSize)
    {
        var (pkgId, fileOffset, payloadSize, hdrSize) = ReadFields(rec, recSize);
        return (rec[..16], pkgId, fileOffset, payloadSize, hdrSize);
    }

    private static (uint PkgId, uint FileOffset, uint PayloadSize, ushort HdrSize) ReadFields(
        ReadOnlySpan<byte> rec, int recSize)
    {
        if (recSize == WpkConstants.IdxRecSizeCompact)
        {
            // hash16 | payload u32 | offset u32 | pkg u16 | hdr u16
            var payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(0x10, 4));
            var fileOff = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(0x14, 4));
            var pkgId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(0x18, 2));
            var hdrSize = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(0x1A, 2));
            return (pkgId, fileOff, payloadSize, hdrSize);
        }

        var pkg = (uint)rec[0x14];
        var off = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(0x18, 4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(0x1C, 4));
        var hdr = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(0x20, 2));
        return (pkg, off, size, hdr);
    }

    internal static List<WpkIndexRecord> ReadIdxIndices(Stream file, int fileCount)
    {
        var recSize = DetectIdxRecSize(file, fileCount);
        Log.Info($"IDX record size: {recSize} bytes");
        file.Seek(WpkConstants.IdxHeadSize, SeekOrigin.Begin);

        if (fileCount < 0 || WpkConstants.IdxHeadSize + (long)fileCount * recSize > file.Length)
        {
            throw new InvalidDataException($"IDX contains too few bytes for {fileCount} records of {recSize} bytes.");
        }

        var indices = new List<WpkIndexRecord>(fileCount);
        Span<byte> rec = stackalloc byte[recSize];
        for (var i = 0; i < fileCount; i++)
        {
            file.ReadExactly(rec);

            var (pkgId, fileOff, payloadSize, hdrSize) = ReadFields(rec, recSize);
            var rawHash = rec[..16];
            var hash = Convert.ToHexStringLower(rawHash);
            var totalSize = (uint)(hdrSize + payloadSize);

            var index = new WpkIndexRecord
            {
                // Python: int.from_bytes(raw_hash, "little") — a 128-bit value that
                // must be truncated to 64 bits for the C# field.
                FileSignature = BinaryPrimitives.ReadUInt64LittleEndian(rawHash),
                FileOffset = fileOff,
                FileLength = totalSize,
                FileOriginalLength = totalSize,
                Filename = hash,
                PkgId = pkgId,
                HdrSize = hdrSize,
                PayloadSize = payloadSize,
                IndexHash = hash,
            };

            indices.Add(index);
            if (Log.IsDebugEnabled)
            {
                Log.Debug($"IDX record {i}: pkg={pkgId} off=0x{fileOff:X} hdr={hdrSize} payload={payloadSize} name={hash}");
            }
        }
        return indices;
    }
}

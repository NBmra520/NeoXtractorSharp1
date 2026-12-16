using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Formats;

namespace NeoXtractor.Core.Wpk;

/// <summary>
/// Payload decoding and nested wrapper unwrapping for WPK entries (core/wpk/payload.py).
/// </summary>
public sealed class WpkPayloadProcessor
{
    private static bool IsDtsz(ReadOnlySpan<byte> data) =>
        data.StartsWith("DTSZ"u8) && data[4..].StartsWith<byte>([0x28, 0xB5, 0x2F, 0xFD]);

    public (byte[] Data, bool Unpacked) MaybeUnpackDtsz(byte[] data, string context)
    {
        if (!IsDtsz(data))
        {
            return (data, false);
        }
        try
        {
            var unpacked = Decompression.ZstdDecompress(data.AsSpan(4));
            if (Log.IsDebugEnabled)
            {
                Log.Debug($"DTSZ unpacked: {context} in={data.Length} out={unpacked.Length}");
            }
            return (unpacked, true);
        }
        catch (Exception exc)
        {
            Log.Warning($"DTSZ decompress failed for {context}: {exc.Message}");
            return (data, false);
        }
    }

    public (byte[] Data, bool Stripped) MaybeStripEnonHeader(byte[] data, string context)
    {
        if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual("ENON"u8))
        {
            return (data, false);
        }
        var stripped = data[4..];
        if (Log.IsDebugEnabled)
        {
            Log.Debug($"ENON header stripped: {context} in={data.Length} out={stripped.Length}");
        }
        return (stripped, true);
    }

    public (byte[] Data, bool Unpacked) MaybeUnpackCobl(byte[] data, string context)
    {
        if (data.Length < 16 || !(data.AsSpan(0, 4).SequenceEqual("LBOC"u8)
                                 || data.AsSpan(0, 4).SequenceEqual("COBL"u8)))
        {
            return (data, false);
        }
        try
        {
            var unpacked = DecodeCoblConcat(data, context);
            if (unpacked.Length == 0)
            {
                Log.Debug($"COBL decode produced empty output for {context}");
                return (data, false);
            }
            Log.Debug($"COBL unpacked: {context} in={data.Length} out={unpacked.Length}");
            return (unpacked, true);
        }
        catch (Exception exc)
        {
            Log.Warning($"COBL decode failed for {context}: {exc.Message}");
            return (data, false);
        }
    }

    public byte[] DecodeCoblConcat(byte[] data, string context)
    {
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        if (magic != 0x434F424C) // "LBOC" little-endian bytes
        {
            throw new InvalidDataException($"bad COBL magic 0x{magic:X8}");
        }
        var blockCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var dataBase = 16L + blockCount * 8;
        if (data.Length < dataBase)
        {
            throw new InvalidDataException($"COBL truncated block table: need >= {dataBase}, got {data.Length}");
        }

        long relOffset = 0;
        using var output = new MemoryStream();
        for (uint blockIndex = 0; blockIndex < blockCount; blockIndex++)
        {
            var tableOffset = 16 + (int)blockIndex * 8;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(tableOffset, 4));
            var extra = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(tableOffset + 4, 2));

            var start = dataBase + relOffset;
            var end = start + size;
            if (end > data.Length)
            {
                throw new InvalidDataException(
                    $"COBL block {blockIndex} out of range: start={start} end={end} size={data.Length}");
            }

            var payload = data[(int)start..(int)end];
            var decoded = DecodeCoblBlock(payload, $"{context} block={blockIndex}");
            output.Write(decoded);
            relOffset += size + extra;
        }
        return output.ToArray();
    }

    public byte[] DecodeCoblBlock(byte[] data, string context)
    {
        if (data.Length == 0)
        {
            return [];
        }

        var (patched, probeLen) = DeobfuscateCoblProbeRegion(data);
        if (probeLen < 4 || patched.Length < 4)
        {
            return data;
        }

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(0, 4));
        var payload = patched[4..];

        return tag switch
        {
            0x4E4F4E45 => payload,                                    // ENON
            0x5A4C4942 => Decompression.ZlibDecompress(payload, 0),  // BILZ
            0x5A535444 => Decompression.ZstdDecompress(payload),     // DTSZ
            0x4C5A3446 => Lz4FrameDecompress(payload),                // F4ZL
            0x4F4F444C => throw new NotSupportedException($"COBL block uses unsupported Oodle codec for {context}"),
            _ => data,
        };
    }

    private static byte[] Lz4FrameDecompress(byte[] payload)
    {
        using var input = new MemoryStream(payload);
        using var decoder = K4os.Compression.LZ4.Streams.LZ4Stream.Decode(input);
        using var output = new MemoryStream();
        decoder.CopyTo(output);
        return output.ToArray();
    }

    public (byte[] Patched, int ProbeLen) DeobfuscateCoblProbeRegion(byte[] data)
    {
        if (data.Length == 0)
        {
            return (data, 0);
        }
        var probeLen = Math.Min(64, data.Length);
        if (probeLen <= 3)
        {
            return (data, 0);
        }

        var chunk = data[..probeLen];
        var fixedBytes = new byte[probeLen];
        for (var i = 0; i < probeLen; i++)
        {
            fixedBytes[i] = (byte)(chunk[probeLen - 1 - i] ^ 0x5A);
        }
        var patched = (byte[])data.Clone();
        Array.Copy(fixedBytes, 0, patched, 0, probeLen);
        return (patched, probeLen);
    }

    public (int Score, string Reason) ScoreSlotStage1Candidate(byte[] data)
    {
        if (data.Length == 0)
        {
            return (-1000, "empty");
        }

        var score = 0;
        var reasons = new List<string>();
        var knownHeads = new (byte[] Magic, int Bonus)[]
        {
            ("ENON"u8.ToArray(), 140), ("NXS3"u8.ToArray(), 140), ("LBOC"u8.ToArray(), 140),
            ("RIFF"u8.ToArray(), 120), ("OggS"u8.ToArray(), 120), ("FSB5"u8.ToArray(), 120),
            ("BKHD"u8.ToArray(), 120), ("DDS "u8.ToArray(), 120), ("PVR"u8.ToArray(), 120),
            ("RGIS"u8.ToArray(), 120), ("VANT"u8.ToArray(), 120), ("NTRK"u8.ToArray(), 120),
            (new byte[] { 0x50, 0x4B, 0x03, 0x04 }, 120), ("CompBlks"u8.ToArray(), 120),
            ("SKELETON"u8.ToArray(), 120), ("NEOXBIN1"u8.ToArray(), 120),
            ("NEOXMESH"u8.ToArray(), 120), ("RAWANIMA"u8.ToArray(), 120),
        };
        foreach (var (magic, bonus) in knownHeads)
        {
            if (data.AsSpan().StartsWith(magic))
            {
                score += bonus;
                reasons.Add($"magic={System.Text.Encoding.Latin1.GetString(magic)}");
                break;
            }
        }

        var headLen = Math.Min(64, data.Length);
        var head = data.AsSpan(0, headLen);
        if (headLen > 0)
        {
            var z5A = 0;
            var unique = new HashSet<byte>();
            foreach (var b in head)
            {
                if (b == 0x5A)
                {
                    z5A++;
                }
                unique.Add(b);
            }
            if (z5A >= 16)
            {
                score -= Math.Min(80, z5A * 2);
                reasons.Add($"z5a={z5A}");
            }
            if (unique.Count <= 8)
            {
                score -= 40;
                reasons.Add($"uniq={unique.Count}");
            }
            else if (unique.Count >= 24)
            {
                score += 15;
                reasons.Add($"uniq={unique.Count}");
            }
        }

        var flags = ArchiveEntryDataFlags.None;
        if (!Detection.IsBinary(data))
        {
            flags |= ArchiveEntryDataFlags.Text;
        }
        var ext = Detection.GetExt(data, flags);
        if (ext != "dat")
        {
            score += 80;
            reasons.Add($"ext={ext}");
        }
        else if (data.Length >= 4 && data[..4].All(c => char.IsAsciiLetter((char)c)))
        {
            score += 20;
            reasons.Add("alpha_head");
        }

        var nulCount = 0;
        foreach (var b in head)
        {
            if (b == 0)
            {
                nulCount++;
            }
        }
        var nulRatio = nulCount / (double)Math.Max(1, headLen);
        if (nulRatio is >= 0.10 and <= 0.75)
        {
            score += 10;
            reasons.Add("structured_nuls");
        }

        return (score, reasons.Count > 0 ? string.Join(",", reasons) : "none");
    }

    public (byte[] Data, bool Decoded, int? Tag, bool SkipHeaderDecode) DecodeSlotPayloadAuto(
        byte[] payload, string context)
    {
        var (withHeader, withDecoded, withTag) = WpkDecryption.TryDecodePayloadStage1(
            payload, $"{context} slot_auto with_header", skipHeaderDecode: false);
        var (noHeader, noDecoded, noTag) = WpkDecryption.TryDecodePayloadStage1(
            payload, $"{context} slot_auto no_header", skipHeaderDecode: true);

        if (withDecoded && noDecoded)
        {
            var (withScore, withReason) = ScoreSlotStage1Candidate(withHeader);
            var (noScore, noReason) = ScoreSlotStage1Candidate(noHeader);
            var chooseNoHeader = noScore > withScore;
            Log.Debug(
                $"slot_file auto-select: {context} with_header(score={withScore},{withReason}) " +
                $"no_header(score={noScore},{noReason}) -> {(chooseNoHeader ? "no_header" : "with_header")}");
            return (chooseNoHeader ? noHeader : withHeader, true,
                chooseNoHeader ? noTag : withTag, chooseNoHeader);
        }
        if (noDecoded)
        {
            return (noHeader, true, noTag, true);
        }
        if (withDecoded)
        {
            return (withHeader, true, withTag, false);
        }
        return (payload, false, null, false);
    }

    /// <summary>Continuously strip simple wrappers and unpack nested payloads.</summary>
    public void UnwrapNestedPayloads(ArchiveEntry entry, string context)
        => PayloadPipeline.Unwrap(entry, context, beforeCompression: TryUnwrapContainer);

    internal void UnwrapForScan(ArchiveEntry entry, string context) =>
        PayloadPipeline.Unwrap(entry, context, beforeCompression: ScanContainer);

    private bool ScanContainer(ArchiveEntry entry, string context)
    {
        var data = entry.Data.AsSpan();
        if (data.StartsWith("ENON"u8) && TryRecordTexture(entry, data[4..], "ENON"))
        {
            return true;
        }
        if (!IsDtsz(data))
        {
            return TryUnwrapContainer(entry, context);
        }

        var frame = data[4..];
        try
        {
            var size = ZstdSharp.Decompressor.GetDecompressedSize(frame);
            if (size > 4 << 20)
            {
                return TryUnwrapContainer(entry, context);
            }

            var buffer = ArrayPool<byte>.Shared.Rent((int)size);
            try
            {
                using var decoder = new ZstdSharp.Decompressor();
                var written = decoder.Unwrap(frame, buffer.AsSpan(0, (int)size));
                var result = buffer.AsSpan(0, written);
                if (!TryRecordTexture(entry, result, "DTSZ"))
                {
                    // The next layer or a content filter needs owned bytes.
                    entry.Data = result.ToArray();
                    entry.UnwrapLayers.Add("DTSZ");
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception exc) when (exc is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.Warning($"DTSZ decompress failed for {context}: {exc.Message}");
            return false;
        }
    }

    private static bool TryRecordTexture(ArchiveEntry entry, ReadOnlySpan<byte> bytes, string layer)
    {
        if (Detection.ScanTexture(bytes) is not { } extension)
        {
            return false;
        }
        entry.UnwrapLayers.Add(layer);
        entry.FileLength = entry.FileOriginalLength = (uint)bytes.Length;
        entry.Extension = entry.SourceExtension = extension;
        entry.Category = Detection.GetFileCategory(extension);
        entry.ReleaseData();
        return true;
    }

    private bool TryUnwrapContainer(ArchiveEntry entry, string context)
    {
        var (enonStripped, didStripEnon) = MaybeStripEnonHeader(entry.Data, context);
        if (didStripEnon)
        {
            entry.Data = enonStripped;
            entry.UnwrapLayers.Add("ENON");
            return true;
        }

        var (dtszData, didDtsz) = MaybeUnpackDtsz(entry.Data, context);
        if (didDtsz)
        {
            entry.Data = dtszData;
            entry.UnwrapLayers.Add("DTSZ");
            return true;
        }

        var (coblData, didCobl) = MaybeUnpackCobl(entry.Data, context);
        if (didCobl)
        {
            entry.Data = coblData;
            entry.UnwrapLayers.Add("COBL");
            return true;
        }

        return false;
    }
}

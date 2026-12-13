using System.Buffers.Binary;

namespace NeoXtractor.Core.Audio.Wwise;

/// <summary>
/// WEM metadata and 16-bit WAV output for PCM, IEEE float and Platinum ADPCM.
/// </summary>
public static class WemPcm
{
    private static ushort Read16(byte[] data, int offset, bool littleEndian) =>
        littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));

    private static uint Read32(byte[] data, int offset, bool littleEndian) =>
        littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    public sealed class PcmInfo
    {
        public ushort FormatTag { get; init; }
        public string Codec { get; init; } = string.Empty;
        public ushort Channels { get; init; }
        public int SampleRate { get; init; }
        public ushort BlockAlign { get; init; }
        public ushort BitsPerSample { get; init; }
        public int BytesPerSample { get; init; }
        public int DataOffset { get; init; }
        public long DataSize { get; init; }
        public long Frames { get; init; }
        public bool LittleEndian { get; init; }
    }

    private static bool IsPcmTag(ushort tag) => tag is 0x0001 or 0x0003;
    private static bool IsAdpcmTag(ushort tag) => tag is 0x0002 or 0x0069;

    /// <summary>Parse a RIFF/RIFX PCM WEM header.</summary>
    public static PcmInfo ParsePcmWem(byte[] data)
    {
        if (data.Length == 0 || data.Length < 12)
        {
            throw new ParseErrorStr("missing RIFF");
        }

        bool littleEndian;
        if (data.AsSpan(0, 4).SequenceEqual("RIFF"u8))
        {
            littleEndian = true;
        }
        else if (data.AsSpan(0, 4).SequenceEqual("RIFX"u8))
        {
            littleEndian = false;
        }
        else
        {
            throw new ParseErrorStr("missing RIFF");
        }

        var riffSize = (long)Read32(data, 4, littleEndian) + 8;
        if (riffSize > data.Length)
        {
            throw new ParseErrorStr("RIFF truncated");
        }

        var fmtOffset = -1;
        var dataOffset = -1;
        long fmtSize = 0;
        long dataSize = 0;

        var chunkOffset = 12;
        while (chunkOffset <= riffSize - 8)
        {
            var fourcc = data.AsSpan(chunkOffset, 4);
            var chunkSize = Read32(data, chunkOffset + 4, littleEndian);

            var nextChunk = WemRiffBounds.NextChunk(chunkOffset, chunkSize, riffSize);
            if (fourcc.SequenceEqual("fmt "u8))
            {
                fmtOffset = chunkOffset + 8;
                fmtSize = chunkSize;
            }
            else if (fourcc.SequenceEqual("data"u8))
            {
                dataOffset = chunkOffset + 8;
                dataSize = chunkSize;
            }

            chunkOffset = nextChunk;
        }

        if (fmtOffset < 0 || dataOffset < 0 || fmtSize < 16)
        {
            throw new ParseErrorStr("expected fmt, data chunks");
        }

        var formatTag = Read16(data, fmtOffset, littleEndian);
        var channels = Read16(data, fmtOffset + 2, littleEndian);
        var sampleRate = (int)Read32(data, fmtOffset + 4, littleEndian);
        var blockAlign = Read16(data, fmtOffset + 12, littleEndian);
        var bitsPerSample = Read16(data, fmtOffset + 14, littleEndian);

        if (dataOffset + dataSize > data.Length)
        {
            throw new ParseErrorStr("data chunk truncated");
        }

        string codec;
        if (IsPcmTag(formatTag))
        {
            codec = "pcm";
        }
        else if (formatTag == WemPtAdpcm.FormatTag)
        {
            codec = "ptadpcm";
        }
        else if (IsAdpcmTag(formatTag))
        {
            codec = "adpcm";
        }
        else
        {
            codec = "unknown";
        }

        int bytesPerSample;
        long frames;
        if (codec == "pcm")
        {
            bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0)
            {
                throw new ParseErrorStr("invalid bits per sample");
            }
            if (blockAlign <= 0)
            {
                blockAlign = (ushort)(channels * bytesPerSample);
            }
            frames = dataSize / (channels * bytesPerSample);
        }
        else if (codec == "ptadpcm")
        {
            bytesPerSample = 0;
            frames = WemPtAdpcm.CountFrames(channels, sampleRate, blockAlign, bitsPerSample, dataSize);
        }
        else if (codec == "adpcm")
        {
            bytesPerSample = 0;
            frames = AdpcmFrames(formatTag, channels, blockAlign, dataSize);
        }
        else
        {
            bytesPerSample = 0;
            frames = 0;
        }

        return new PcmInfo
        {
            FormatTag = formatTag,
            Codec = codec,
            Channels = channels,
            SampleRate = sampleRate,
            BlockAlign = blockAlign,
            BitsPerSample = bitsPerSample,
            BytesPerSample = bytesPerSample,
            DataOffset = dataOffset,
            DataSize = dataSize,
            Frames = frames,
            LittleEndian = littleEndian,
        };
    }

    private static long AdpcmFrames(ushort formatTag, int channels, int blockAlign, long dataSize)
    {
        if (channels <= 0 || blockAlign <= 0)
        {
            return 0;
        }
        int samplesPerBlock;
        if (formatTag == 0x0069) // IMA ADPCM
        {
            samplesPerBlock = (blockAlign - 4 * channels) * 2 / channels + 1;
        }
        else if (formatTag == 0x0002) // MS ADPCM
        {
            samplesPerBlock = 2 + (blockAlign - 7 * channels) * 2 / channels;
        }
        else
        {
            return 0;
        }
        if (samplesPerBlock <= 0)
        {
            return 0;
        }
        return dataSize / blockAlign * samplesPerBlock;
    }

    private static byte[] ToS16(byte[] data, int bits, bool littleEndian)
    {
        var count = data.Length / (bits / 8);
        if (count == 0)
        {
            return [];
        }

        if (bits == 16)
        {
            if (littleEndian)
            {
                return data[..(count * 2)];
            }
            var values = new short[count];
            for (var i = 0; i < count; i++)
            {
                values[i] = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(i * 2, 2));
            }
            var output = new byte[count * 2];
            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), values[i]);
            }
            return output;
        }

        if (bits == 8)
        {
            // 8-bit WAV samples are unsigned
            var pcm = new short[count];
            for (var i = 0; i < count; i++)
            {
                pcm[i] = (short)((data[i] - 128) * 256);
            }
            var output = new byte[count * 2];
            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), pcm[i]);
            }
            return output;
        }

        if (bits == 24)
        {
            var output = new byte[count * 2];
            var size = data.Length;
            const int step = 3;
            for (var i = 0; i < count; i++)
            {
                var offset = i * step;
                if (offset + step > size)
                {
                    break;
                }
                var value = littleEndian
                    ? ((data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16)
                       << 8) >> 8 // sign-extend 24-bit
                    : (((data[offset] << 16) | data[offset + 1] << 8 | data[offset + 2])
                       << 8) >> 8;
                var sample = value >> 8;
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), (short)sample);
            }
            return output;
        }

        if (bits == 32)
        {
            var pcm = new short[count];
            for (var i = 0; i < count; i++)
            {
                var value = littleEndian
                    ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * 4, 4))
                    : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i * 4, 4));
                pcm[i] = (short)(value >> 16);
            }
            var output = new byte[count * 2];
            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), pcm[i]);
            }
            return output;
        }

        throw new ParseErrorStr("unsupported bits per sample");
    }

    private static byte[] ToS16Float(byte[] data, bool littleEndian)
    {
        var count = data.Length / 4;
        if (count == 0)
        {
            return [];
        }
        var pcm = new short[count];
        for (var i = 0; i < count; i++)
        {
            var value = littleEndian
                ? BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i * 4, 4))
                : BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(i * 4, 4));
            var sample = (int)(value * 32767.0f);
            if (sample > 32767)
            {
                sample = 32767;
            }
            else if (sample < -32768)
            {
                sample = -32768;
            }
            pcm[i] = (short)sample;
        }
        var output = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), pcm[i]);
        }
        return output;
    }

    /// <summary>Canonical 44-byte-header 16-bit PCM WAV (WavConverter.WritePcmWav).</summary>
    public static byte[] WritePcmWav(byte[] pcm16, int channels, int sampleRate)
    {
        var output = CreatePcmWav(pcm16.Length, channels, sampleRate);
        pcm16.CopyTo(output, 44);
        return output;
    }

    internal static byte[] CreatePcmWav(int pcmLength, int channels, int sampleRate)
    {
        const int bitsPerSample = 16;
        var blockAlign = channels * (bitsPerSample / 8);
        var byteRate = sampleRate * blockAlign;

        var header = new byte[checked(44 + pcmLength)];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)(36 + pcmLength));
        "WAVE"u8.CopyTo(header.AsSpan(8, 4));
        "fmt "u8.CopyTo(header.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), bitsPerSample);
        "data"u8.CopyTo(header.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), (uint)pcmLength);

        return header;
    }

    /// <summary>Convert a PCM or Platinum ADPCM WEM to 16-bit PCM WAV bytes; WemError for other codecs.</summary>
    public static byte[] ToWav(byte[] data)
    {
        var info = ParsePcmWem(data);

        if (info.Codec == "ptadpcm")
        {
            return WemPtAdpcm.ToWav(data, info);
        }
        if (info.Codec == "adpcm")
        {
            throw new WemError($"ADPCM WEM decoding is not supported (format tag 0x{info.FormatTag:X4})");
        }
        if (info.Codec != "pcm")
        {
            throw new WemError($"unsupported WEM codec (format tag 0x{info.FormatTag:X4})");
        }

        var start = info.DataOffset;
        var end = start + (int)info.DataSize;
        var raw = data[start..end];

        byte[] pcm16;
        if (info.FormatTag == 0x0003)
        {
            if (info.BitsPerSample != 32)
            {
                throw new WemError("unsupported float WEM sample size");
            }
            pcm16 = ToS16Float(raw, info.LittleEndian);
        }
        else
        {
            pcm16 = ToS16(raw, info.BitsPerSample, info.LittleEndian);
        }

        return WritePcmWav(pcm16, info.Channels, info.SampleRate);
    }
}

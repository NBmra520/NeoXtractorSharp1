using System.Buffers.Binary;

namespace NeoXtractor.Core.Audio.Wwise;

/// <summary>
/// Wwise WEM audio conversion facade (core/wem/__init__.py).
/// </summary>
public static class Wem
{
    /// <summary>WemInfo: identified codec and stream properties.</summary>
    public sealed record WemInfo(string Codec, int Channels, int SampleRate, long DurationSamples, bool IsBank);

    /// <summary>Read the fmt chunk fields shared by all WEM codecs (_riff_fmt).</summary>
    public static IReadOnlyDictionary<string, object> RiffFmt(byte[] data)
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

        var riffSize = (long)(littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4))) + 8;
        if (riffSize > data.Length)
        {
            throw new ParseErrorStr("RIFF truncated");
        }

        var fmtOffset = -1;
        var fmtSize = 0L;
        var dataSize = 0L;

        var chunkOffset = 12;
        while (chunkOffset <= riffSize - 8)
        {
            var chunkSize = littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(chunkOffset + 4, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(chunkOffset + 4, 4));
            var fourcc = data.AsSpan(chunkOffset, 4);
            var nextChunk = WemRiffBounds.NextChunk(chunkOffset, chunkSize, riffSize);
            if (fourcc.SequenceEqual("fmt "u8))
            {
                fmtOffset = chunkOffset + 8;
                fmtSize = chunkSize;
            }
            else if (fourcc.SequenceEqual("data"u8))
            {
                dataSize = chunkSize;
            }
            chunkOffset = nextChunk;
        }

        if (fmtOffset < 0 || fmtSize < 16)
        {
            throw new ParseErrorStr("expected fmt chunk");
        }

        var tag = littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(fmtOffset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(fmtOffset, 2));
        var channels = littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(fmtOffset + 2, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(fmtOffset + 2, 2));
        var sampleRate = littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(fmtOffset + 4, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(fmtOffset + 4, 4));

        return new Dictionary<string, object>
        {
            ["format_tag"] = tag,
            ["channels"] = channels,
            ["sample_rate"] = (int)sampleRate,
            ["fmt_offset"] = fmtOffset,
            ["data_size"] = dataSize,
            ["little_endian"] = littleEndian,
        };
    }

    /// <summary>Identify a WEM payload without converting it (probe).</summary>
    public static WemInfo Probe(byte[] data)
    {
        if (data.AsSpan().StartsWith("BKHD"u8))
        {
            return new WemInfo("bank", 0, 0, 0, true);
        }
        if (data.AsSpan().StartsWith("AKPK"u8))
        {
            return new WemInfo("pck", 0, 0, 0, false);
        }

        int channels;
        int sampleRate;
        ushort tag;
        try
        {
            var fmt = RiffFmt(data);
            tag = System.Convert.ToUInt16(fmt["format_tag"]);
            channels = System.Convert.ToInt32(fmt["channels"]);
            sampleRate = System.Convert.ToInt32(fmt["sample_rate"]);
        }
        catch (Exception exc)
        {
            Infrastructure.Log.Debug($"probe riff fmt failed: {exc.Message}");
            return new WemInfo("unknown", 0, 0, 0, false);
        }

        // Opus payloads are standard Ogg Opus streams inside a fake fmt chunk.
        if (WemOpus.IsOpusWem(data))
        {
            try
            {
                var opus = new WemOpus.WwiseRiffOpusStream(data);
                var (headChannels, preSkip, _) = WemOpus.ParseOpusHead(opus.OggData);
                if (headChannels != 0)
                {
                    channels = headChannels;
                }
                if (sampleRate == 0)
                {
                    sampleRate = 48000;
                }
                var granule = WemOpus.LastGranule(opus.OggData);
                var duration = granule > (ulong)preSkip ? (long)(granule - (ulong)preSkip) : 0;
                return new WemInfo("opus", channels, sampleRate, duration, false);
            }
            catch
            {
                return new WemInfo("opus", channels, sampleRate, 0, false);
            }
        }

        if (tag == 0xFFFF)
        {
            // Vorbis WEM: the RIFF header carries the exact per-channel sample count.
            try
            {
                var vorbis = new WwiseRiffVorbis(data);
                return new WemInfo("vorbis", vorbis.Channels, vorbis.SampleRate,
                    vorbis.SampleCount, false);
            }
            catch
            {
                return new WemInfo("vorbis", channels, sampleRate, 0, false);
            }
        }

        WemPcm.PcmInfo info;
        try
        {
            info = WemPcm.ParsePcmWem(data);
        }
        catch
        {
            return new WemInfo("unknown", channels, sampleRate, 0, false);
        }

        return new WemInfo(info.Codec, info.Channels, info.SampleRate, info.Frames, false);
    }

    /// <summary>Vorbis WEM -> standard Ogg Vorbis bytes (to_ogg).</summary>
    public static byte[] ToOgg(byte[] data, bool inlineCodebooks = false, string? codebookFile = null)
    {
        if (data.AsSpan().StartsWith("BKHD"u8))
        {
            throw new WemError("input is a BKHD bank container, not a WEM");
        }
        if (WemOpus.IsOpusWem(data))
        {
            throw new WemError("input is an Opus WEM, use to_opus()");
        }

        ushort tag;
        try
        {
            tag = System.Convert.ToUInt16(RiffFmt(data)["format_tag"]);
        }
        catch (WemError)
        {
            throw;
        }
        catch (Exception exc)
        {
            throw new WemError(exc.Message, exc);
        }

        if (tag != 0xFFFF)
        {
            throw new WemError($"not a Vorbis WEM (format tag 0x{tag:X4})");
        }

        try
        {
            var converter = new WwiseRiffVorbis(
                data,
                codebookFile: codebookFile,
                inlineCodebooks: inlineCodebooks);
            return converter.GenerateOgg();
        }
        catch (WemError)
        {
            throw;
        }
        catch (Exception exc)
        {
            throw new WemError(exc.Message, exc);
        }
    }

    /// <summary>Opus WEM -> .opus (embedded Ogg Opus stream extracted unchanged).</summary>
    public static byte[] ToOpus(byte[] data)
    {
        if (!WemOpus.IsOpusWem(data))
        {
            throw new WemError("input is not an Opus WEM");
        }
        try
        {
            return new WemOpus.WwiseRiffOpusStream(data).GetOggData();
        }
        catch (WemError)
        {
            throw;
        }
        catch (Exception exc)
        {
            throw new WemError(exc.Message, exc);
        }
    }

    /// <summary>PCM or Platinum ADPCM WEM -> 16-bit PCM WAV bytes (to_wav).</summary>
    public static byte[] ToWav(byte[] data)
    {
        if (data.AsSpan().StartsWith("BKHD"u8))
        {
            throw new WemError("input is a BKHD bank container, not a WEM");
        }

        ushort tag;
        try
        {
            tag = System.Convert.ToUInt16(RiffFmt(data)["format_tag"]);
        }
        catch (WemError)
        {
            throw;
        }
        catch (Exception exc)
        {
            throw new WemError(exc.Message, exc);
        }

        if (tag == 0xFFFF)
        {
            throw new WemError("Vorbis WEM decoding is not supported");
        }
        if (WemOpus.IsOpusWem(data))
        {
            throw new WemError("Opus WEM decoding is not supported");
        }

        try
        {
            return WemPcm.ToWav(data);
        }
        catch (WemError)
        {
            throw;
        }
        catch (Exception exc)
        {
            throw new WemError(exc.Message, exc);
        }
    }

    /// <summary>Convert a WEM payload to the requested container (convert).</summary>
    public static byte[] Convert(byte[] data, string target)
    {
        target = target.ToLowerInvariant().TrimStart('.');
        return target switch
        {
            "ogg" => ToOgg(data),
            "opus" => ToOpus(data),
            "wav" => ToWav(data),
            _ => throw new WemError($"unknown target '{target}' (expected 'ogg', 'opus' or 'wav')"),
        };
    }
}

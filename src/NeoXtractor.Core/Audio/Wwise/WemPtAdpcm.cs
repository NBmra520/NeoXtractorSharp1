using System.Buffers.Binary;

namespace NeoXtractor.Core.Audio.Wwise;

// Format reference: vgmstream/src/coding/ptadpcm_decoder.c (see licenses/LICENSE.vgmstream.txt).
internal static class WemPtAdpcm
{
    internal const ushort FormatTag = 0x8311;

    internal static long CountFrames(int channels, int sampleRate, int align, int bits, long size)
    {
        if (channels <= 0 || bits != 4 || sampleRate <= 0 || (long)sampleRate * channels * 2 > uint.MaxValue ||
            (align != 36 * channels && align != 260 * channels) || size == 0 || size % align != 0)
        {
            throw new ParseErrorStr("Invalid Platinum ADPCM format or incomplete audio block");
        }
        return size / align * SamplesPerBlock(align / channels);
    }

    private static int SamplesPerBlock(int bytes) => 2 + (bytes - 5) * 2;

    internal static byte[] ToWav(byte[] data, WemPcm.PcmInfo info)
    {
        var channels = info.Channels;
        var bytes = info.BlockAlign / channels;
        var samples = SamplesPerBlock(bytes);
        var length = info.Frames * channels * sizeof(short);
        if (length > Array.MaxLength - 44)
        {
            throw new WemError("Decoded Platinum ADPCM exceeds the WAV buffer limit");
        }

        var wav = WemPcm.CreatePcmWav((int)length, channels, info.SampleRate);
        var input = data.AsSpan(info.DataOffset, (int)info.DataSize);
        var output = wav.AsSpan(44);
        while (!input.IsEmpty)
        {
            for (var channel = 0; channel < channels; channel++)
            {
                DecodeBlock(input[..bytes], output[(channel * 2)..], channels * 2);
                input = input[bytes..];
            }
            output = output[(samples * channels * 2)..];
        }
        return wav;
    }

    private static void DecodeBlock(ReadOnlySpan<byte> block, Span<byte> pcm, int stride)
    {
        ReadOnlySpan<int> levels = [1, 3, 5, 7, 10, 14, 20, 28];
        ReadOnlySpan<int> adjustments = [-1, 0, 0, 0, 1, 1, 2, 2];

        // Both predictor seeds are audible samples. The first residual is in the low nibble.
        var older = BinaryPrimitives.ReadInt16LittleEndian(block);
        var newer = BinaryPrimitives.ReadInt16LittleEndian(block[2..]);
        BinaryPrimitives.WriteInt16LittleEndian(pcm, older);
        BinaryPrimitives.WriteInt16LittleEndian(pcm[stride..], newer);
        int scale = block[4];
        for (var frame = 2; frame < SamplesPerBlock(block.Length); frame++)
        {
            var packed = block[5 + (frame - 2) / 2];
            var code = (frame & 1) == 0 ? packed & 15 : packed >> 4;
            var magnitude = code < 8 ? 7 - code : code - 8;
            var delta = 0;
            if (scale < 12)
            {
                delta = (levels[magnitude] << scale) >> 1;
                scale = Math.Clamp(scale + adjustments[magnitude], 0, 11);
            }
            else
            {
                // Reserved scale entries predict once with zero residual and reset.
                scale = 0;
            }

            var predicted = 2 * newer - older + (code < 8 ? -delta : delta);
            older = newer;
            newer = (short)Math.Clamp(predicted, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcm[(frame * stride)..], newer);
        }
    }
}

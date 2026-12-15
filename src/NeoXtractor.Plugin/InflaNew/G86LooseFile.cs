using System.Text;
using NeoXtractor.Core.Formats;

namespace NeoXtractor.Plugin.InflaNew;

/// <summary>
/// Result of reading one Infinite Lagrange loose hotfix file.
/// </summary>
internal readonly record struct G86LooseResult(byte[] Data, bool Cipher, bool Unpacked)
{
    public bool Changed => Cipher || Unpacked;
}

/// <summary>
/// Decides whether a loose hotfix file is G86 ciphertext, then unpacks an NXZ/G86 script.
/// </summary>
internal static class G86LooseFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static G86LooseResult Apply(byte[] source)
    {
        var cipher = NeedsDecode(source);
        var data = cipher ? G86LooseCipher.Decode(source) : source;
        if (!Decompression.CheckNxs3(data))
        {
            return new G86LooseResult(data, cipher, false);
        }

        var unpacked = Decompression.UnpackNxs3(data);
        var didUnpack = !unpacked.AsSpan().SequenceEqual(data);
        return new G86LooseResult(didUnpack ? unpacked : data, cipher, didUnpack);
    }

    internal static bool NeedsDecode(ReadOnlySpan<byte> source)
    {
        // The leftover tail uses a different transform, so the probe stops on a word boundary.
        var length = Math.Min(256, source.Length) & ~3;
        if (length < 4)
        {
            return false;
        }

        var sample = source[..length];
        return !Recognized(sample) && Recognized(G86LooseCipher.Decode(sample));
    }

    private static bool Recognized(ReadOnlySpan<byte> bytes)
    {
        if (HasKnownHeader(bytes))
        {
            return true;
        }

        var text = bytes.TrimStart(" \t\r\n"u8);
        if (text.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
        {
            text = text[3..].TrimStart(" \t\r\n"u8);
        }

        return IsStructuredText(text) || IsProse(text);
    }

    private static bool HasKnownHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4)
        {
            return false;
        }

        // Packed NXZ/G86 and NXS3 are included so the loose cipher does not run before unpacking.
        if (bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47]) ||
            bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF]) ||
            bytes.StartsWith<byte>([0xAB, 0x4B, 0x54, 0x58]) ||
            bytes.StartsWith<byte>([0x34, 0x80, 0xC8, 0xBB]) ||
            bytes.StartsWith<byte>([0x38, 0x00, 0x00, 0x00, 0x34, 0x00, 0x64, 0x00]) ||
            bytes.StartsWith<byte>([0x13, 0xAB, 0xA1, 0x5C]) ||
            bytes.StartsWith<byte>([0x01, 0x00, 0x05, 0x00, 0x00, 0x00]) ||
            bytes.StartsWith<byte>([0xE3, 0x00, 0x00, 0x00]) ||
            bytes.StartsWith<byte>([0x63, 0x00, 0x00, 0x00]) ||
            bytes.StartsWith<byte>([0x4C, 0x0F, 0x00, 0x00]) ||
            bytes.StartsWith<byte>([0x27, 0xE3, 0x00, 0x01]) ||
            bytes.StartsWith("NXBI"u8) || bytes.StartsWith("NXSC"u8) || bytes.StartsWith("NSXC"u8) ||
            bytes.StartsWith("NFXO"u8) || bytes.StartsWith("DDS "u8) || bytes.StartsWith("OggS"u8) ||
            bytes.StartsWith("RIFF"u8) || bytes.StartsWith("BKHD"u8) || bytes.StartsWith("FSB5"u8) ||
            bytes.StartsWith("GIF8"u8) || bytes.StartsWith("8BPS"u8) || bytes.StartsWith("CompBlks"u8) ||
            bytes.StartsWith("NEOXMESH"u8) || bytes.StartsWith("NXS3\x03\x00\x00\x01"u8) ||
            bytes.StartsWith("NXZ\0G86\0"u8) || bytes.StartsWith("PK\x03\x04"u8) ||
            (bytes.Length >= 8 && bytes[4..8].SequenceEqual("ftyp"u8)))
        {
            return true;
        }

        return bytes.Length >= 0x3B && bytes.Slice(0x34, 7).SequenceEqual("2.1.0.0"u8);
    }

    private static bool IsStructuredText(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty || text[0] is not ((byte)'<' or (byte)'{' or (byte)'['))
        {
            return false;
        }

        return IsCleanText(text);
    }

    // Logs, file lists, HLSL and .nfx have no container magic. Ciphertext from this
    // transform does not stay valid UTF-8, so readable text is kept and only adopted after decoding.
    private static bool IsProse(ReadOnlySpan<byte> text)
    {
        if (text.Length < 8 || !IsCleanText(text))
        {
            return false;
        }

        // The probe is word-aligned, so it can cut a UTF-8 sequence in half.
        var valid = text;
        for (var trim = 0; ; trim++)
        {
            try
            {
                _ = StrictUtf8.GetString(valid);
                break;
            }
            catch (DecoderFallbackException)
            {
                if (trim == 3 || valid.Length == 0)
                {
                    return false;
                }

                valid = valid[..^1];
            }
        }

        var letters = 0;
        var nonAscii = false;
        foreach (var b in valid)
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z')
            {
                letters++;
            }
            else if (b >= 128)
            {
                nonAscii = true;
            }
        }

        return letters >= 2 || (nonAscii && valid.Length >= 32);
    }

    private static bool IsCleanText(ReadOnlySpan<byte> text)
    {
        foreach (var b in text)
        {
            if (b < 32 && b is not (9 or 10 or 13))
            {
                return false;
            }
        }

        return true;
    }
}

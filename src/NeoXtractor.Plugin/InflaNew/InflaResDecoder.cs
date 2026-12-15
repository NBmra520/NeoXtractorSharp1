using System.Buffers.Binary;
using System.Text.Unicode;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.InflaNew;

internal sealed class InflaResDecoder : ILooseFileDecoder
{
    public bool CanDecodeConcurrently => true;

    public LooseFileResult? Decode(string relativePath, byte[] source)
    {
        var extension = Path.GetExtension(relativePath).TrimStart('.');
        var data = DecodeLoose(source, extension);
        var encrypted = !ReferenceEquals(data, source);
        if (Decompression.CheckNxs3(data))
        {
            return new LooseFileResult(Decompression.UnpackNxs3(data), null,
                ArchiveEntryDataFlags.Nxs3Packed, encrypted ? ["G86", "NXS3"] : ["NXS3"]);
        }
        return encrypted ? new LooseFileResult(data, extension, ArchiveEntryDataFlags.None, ["G86"]) : null;
    }

    private static byte[] DecodeLoose(byte[] source, string extension)
    {
        if (Decompression.CheckNxs3(source))
        {
            return source;
        }

        var sample = source.AsSpan(0, Math.Min(256, source.Length));
        var shader = extension.Equals("hlsl", StringComparison.OrdinalIgnoreCase) ||
                     extension.Equals("nfx", StringComparison.OrdinalIgnoreCase);
        if (shader || extension.Equals("txt", StringComparison.OrdinalIgnoreCase))
        {
            if (IsText(source, shader) || Recognized(sample))
            {
                return source;
            }

            var decoded = G86LooseCipher.Decode(source);
            return IsText(decoded, shader) || Recognized(decoded.AsSpan(0, sample.Length)) ? decoded : source;
        }

        if (sample.Length < 4 || Recognized(sample))
        {
            return source;
        }

        var probe = G86LooseCipher.Decode(sample);
        if (!Recognized(probe))
        {
            return source;
        }
        return sample.Length == source.Length ? probe : G86LooseCipher.Decode(source);
    }

    private static bool IsText(ReadOnlySpan<byte> bytes, bool shader)
    {
        if (!HasTextCharacters(bytes))
        {
            return false;
        }
        if (Utf8.IsValid(bytes))
        {
            return true;
        }

        // Some shaders contain legacy-encoded comments after an ASCII directive or declaration.
        var start = bytes.TrimStart(" \t\r\n"u8);
        return shader && (start.StartsWith("//"u8) || start.StartsWith("#include "u8) ||
                          start.StartsWith("#define "u8) || start.StartsWith("#ifndef "u8) ||
                          start.StartsWith("Texture2D"u8));
    }

    private static bool IsCsb(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8)
        {
            return false;
        }
        var root = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var tableSize = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        var objectSize = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        return root == 4 + tableSize && tableSize >= 4 && tableSize % 2 == 0 &&
               objectSize >= 4 && root + objectSize <= bytes.Length &&
               BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)root..]) == tableSize;
    }

    private static bool Recognized(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("NXSC"u8) || IsCsb(bytes) ||
            bytes.StartsWith("NXZ\0G86\0"u8) || bytes.StartsWith("NXS3\x03\x00\x00\x01"u8) ||
            bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47]) ||
            bytes.StartsWith<byte>([0x34, 0x80, 0xC8, 0xBB]) || bytes.StartsWith("NXBI"u8) ||
            bytes.StartsWith("DDS "u8) || bytes.StartsWith("OggS"u8) || bytes.StartsWith("RIFF"u8) ||
            bytes.StartsWith("BKHD"u8) || bytes.StartsWith("NEOXMESH"u8) ||
            bytes.StartsWith<byte>([0xAB, 0x4B, 0x54, 0x58]) || bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF]) ||
            (bytes.Length >= 8 && bytes[4..8].SequenceEqual("ftyp"u8)))
        {
            return true;
        }

        var text = bytes.TrimStart(" \t\r\n"u8);
        if (text.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
        {
            text = text[3..].TrimStart(" \t\r\n"u8);
        }
        if (text.IsEmpty || text[0] is not ((byte)'<' or (byte)'{' or (byte)'['))
        {
            return false;
        }

        return HasTextCharacters(text);
    }

    private static bool HasTextCharacters(ReadOnlySpan<byte> text)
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

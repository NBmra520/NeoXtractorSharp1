using System.Buffers.Binary;
using System.Numerics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace NeoXtractor.Plugin.Stzb;

internal sealed record StzbAssembly(string Filename, byte[] Image)
{
    private const int TrailerSize = 24;

    public static StzbAssembly? Decode(byte[] source)
    {
        var data = source.AsSpan();
        if (data.Length < 512 || !data.StartsWith("MZ"u8))
        {
            return null;
        }

        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(data[60..]);
        if (peOffset < 64 || peOffset > data.Length - 24 || !data[peOffset..].StartsWith("PE\0\0"u8))
        {
            return null;
        }

        var section = peOffset + 24 + BinaryPrimitives.ReadUInt16LittleEndian(data[(peOffset + 20)..]);
        if (section > data.Length - 40 || !data[section..].StartsWith(".text\0\0\0"u8))
        {
            return null;
        }

        var hasTrailer = data[^8..^4].SequenceEqual("ISXN"u8);
        if (hasTrailer && !MD5.HashData(data[..^TrailerSize]).AsSpan().SequenceEqual(data[^TrailerSize..^8]))
        {
            throw new InvalidDataException("STZB assembly trailer checksum mismatch.");
        }

        var fields = section + 8;
        var length = (uint)data.Length;
        var mask = BitOperations.RotateLeft(length, 16);
        var address = BinaryPrimitives.ReadUInt32LittleEndian(data[(fields + 4)..]);
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(data[(fields + 12)..]);
        var masked = (address ^ mask) == 0x2000 && (offset ^ mask) == 0x200;
        if (!hasTrailer && !masked && (address != 0x2000 || offset != 0x200))
        {
            return null;
        }

        var image = hasTrailer ? source[..^TrailerSize] : masked ? source[..] : source;
        if (masked)
        {
            // The mask includes the ISXN trailer when present. RVA and file offset swap its halfwords.
            for (var i = 0; i < 4; i++)
            {
                var word = image.AsSpan(fields + i * 4, 4);
                var key = i % 2 == 0 ? length : mask;
                BinaryPrimitives.WriteUInt32LittleEndian(word, BinaryPrimitives.ReadUInt32LittleEndian(word) ^ key);
            }
        }

        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata && !masked && !hasTrailer)
            {
                return null;
            }

            var metadata = pe.GetMetadataReader();
            var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                name.AsSpan().ContainsAny("/\\:<>\"|?*") || name.Any(char.IsControl))
            {
                throw new InvalidDataException("Invalid STZB assembly name.");
            }

            return new StzbAssembly(name + ".dll", image);
        }
        catch (BadImageFormatException exception)
        {
            throw new InvalidDataException("Invalid STZB assembly metadata.", exception);
        }
    }
}

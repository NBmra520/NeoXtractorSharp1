using System.Buffers.Binary;
using AssetRipper.TextureDecoder.Astc;
using AssetRipper.TextureDecoder.Bc;
using AssetRipper.TextureDecoder.Etc;
using AssetRipper.TextureDecoder.Rgb.Formats;
using Pfim;

namespace NeoXtractor.Core.Images;

/// <summary>
/// Image conversion for NeoX texture containers. Ported from core/images.py.
/// The Python implementation uses texture2ddecoder (Unity Texture2DDecoder) —
/// this uses AssetRipper.TextureDecoder, a C# port of the same decoder, so
/// decoded pixels are bit-identical.
/// </summary>
public static class TextureConverter
{
    private static readonly HashSet<string> KernelExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "dds", "tga", "psd", "pvr", "ktx", "ktx_low", "astc", "cbk",
    };

    public static bool Supports(ReadOnlySpan<byte> data, string extension) =>
        KernelExtensions.Contains(extension) || data.StartsWith("CompBlks"u8) || PvrOffset(data) >= 0;

    private static int PvrOffset(ReadOnlySpan<byte> data) =>
        data.StartsWith("PVR\x03"u8) ? 0 : data.StartsWith("ENONPVR\x03"u8) ? 4 : -1;

    /// <summary>Identify and convert image data to an ImageData (convert_image).</summary>
    public static ImageData Convert(byte[] data, string extension)
    {
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual("CompBlks"u8))
        {
            // Packaging re-encodes textures as CompBlks while keeping the
            // original .dds name, so decode by content, not by extension.
            return ConvertCompBlks(data);
        }

        var pvrOffset = PvrOffset(data);
        if (pvrOffset >= 0) return ConvertPvr(pvrOffset == 0 ? data : data[pvrOffset..]);

        return extension.ToLowerInvariant() switch
        {
            "dds" or "tga" => ConvertPfim(data),
            "psd" => ConvertPsd(data),
            "pvr" => ConvertPvr(data),
            "ktx" or "ktx_low" => ConvertKtx(data),
            "astc" => ConvertAstc(data),
            "cbk" => ConvertCompBlks(data),
            _ => throw new NotSupportedException($"Unsupported image format: {extension}"),
        };
    }

    internal static int GetPitch(int width) => Math.Max(1, (width + 3) / 4) * 16;

    internal static int GetAstcFileSize(int width, int height, int blockX, int blockY) =>
        (width + blockX - 1) / blockX * ((height + blockY - 1) / blockY) * 16;

    private static byte[] ValidateAstcPayload(byte[] data, int width, int height, int blockX, int blockY)
    {
        var expected = GetAstcFileSize(width, height, blockX, blockY);
        if (data.Length < expected)
        {
            throw new InvalidDataException(
                $"ASTC payload truncated for {blockX}x{blockY}: expected {expected}, got {data.Length}");
        }
        return data[..expected];
    }

    /// <summary>
    /// Decode one compressed texture format into RGBA8888
    /// (_decode_correct_format). "RGBA8" is raw RGBA input.
    /// </summary>
    public static ImageData DecodeFormat(string format, byte[] data, int width, int height,
        int blockX = 4, int blockY = 4)
    {
        if (format == "RGBA8")
        {
            return new ImageData(width, height, data[..(width * height * 4)]);
        }

        byte[] bgra;
        switch (format)
        {
            case "ASTC":
                data = ValidateAstcPayload(data, width, height, blockX, blockY);
                AstcDecoder.DecodeASTC<ColorBGRA<byte>, byte>(
                    data, width, height, blockX, blockY, out bgra);
                break;
            case "BC1":
                bgra = BlockDecoders.DecodeBc1(data, width, height);
                break;
            case "BC2":
                Bc2.Decompress<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "BC3":
                bgra = BlockDecoders.DecodeBc3(data, width, height);
                break;
            case "BC4":
                bgra = BlockDecoders.DecodeBc4(data, width, height);
                break;
            case "BC5":
                Bc5.Decompress<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "BC7":
                Bc7.Decompress<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "ETC1":
                EtcDecoder.DecompressETC<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "ETC2":
                EtcDecoder.DecompressETC2<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "ETC2A1":
                bgra = Etc2A1Decoder.Decode(data, width, height);
                break;
            case "ETC2A8":
                EtcDecoder.DecompressETC2A8<ColorBGRA<byte>, byte>(data, width, height, out bgra);
                break;
            case "PVRTC":
                bgra = PvrtcDecoder.Decode(data, width, height);
                break;
            default:
                throw new NotSupportedException($"Unsupported texture format: {format}");
        }

        return ImageData.FromBgra(width, height, bgra);
    }

    /// <summary>Convert a CompBlks/CBK payload (compblks_convert).</summary>
    public static ImageData ConvertCompBlks(byte[] data)
    {
        if (data.Length < 28)
        {
            throw new InvalidDataException("Truncated CompBlks header");
        }

        var fmt = data.AsSpan(8, 2);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
        var imageData = data[28..];

        if (fmt.SequenceEqual(new byte[] { 0xF3, 0x83 }))
        {
            return DecodeFormat("BC3", imageData, width, height);
        }
        if (fmt.SequenceEqual(new byte[] { 0x78, 0x92 }))
        {
            return DecodeFormat("ETC2A8", imageData, width, height);
        }
        if (fmt.SequenceEqual(new byte[] { 0x74, 0x92 }))
        {
            return DecodeFormat("ETC2", imageData, width, height);
        }
        throw new NotSupportedException($"Unsupported CBK payload format {System.Convert.ToHexString(fmt)}");
    }

    /// <summary>Convert a PVR container (pvr_convert).</summary>
    public static ImageData ConvertPvr(byte[] data)
    {
        if (data.Length < 52)
        {
            throw new InvalidDataException("Truncated PVR header");
        }

        var pixelFormat = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8, 8));
        var height = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24, 4));
        var width = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
        var metaDataSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(48, 4));
        var offset = 52L + metaDataSize;
        if (offset > data.Length)
        {
            throw new InvalidDataException("PVR metadata exceeds file size");
        }
        var imageData = data[(int)offset..];

        return pixelFormat switch
        {
            3 => DecodeFormat("PVRTC", imageData, (int)width, (int)height),
            7 => DecodeFormat("BC1", imageData, (int)width, (int)height),
            11 => DecodeFormat("BC3", imageData, (int)width, (int)height),
            12 => DecodeFormat("BC4", imageData, (int)width, (int)height),
            27 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 4, 4),
            28 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 5, 4),
            29 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 5, 5),
            30 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 6, 5),
            31 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 6, 6),
            32 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 8, 5),
            33 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 8, 6),
            34 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 8, 8),
            35 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 10, 5),
            36 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 10, 6),
            37 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 10, 8),
            38 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 10, 10),
            39 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 12, 10),
            40 => DecodeFormat("ASTC", imageData, (int)width, (int)height, 12, 12),
            _ => throw new NotSupportedException($"Unsupported PVR pixel format: {pixelFormat}"),
        };
    }

    /// <summary>Convert a KTX 1.x container (ktx_convert).</summary>
    public static ImageData ConvertKtx(byte[] data)
    {
        if (data.Length < 68)
        {
            throw new InvalidDataException("Truncated KTX header");
        }

        var glInternalFormat = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
        var width = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(36, 4));
        var height = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(40, 4));
        var bytesOfKeyValueData = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(60, 4));
        var sizeOffset = 64L + bytesOfKeyValueData;
        if (sizeOffset + 4 > data.Length)
        {
            throw new InvalidDataException("KTX key/value data exceeds file size");
        }
        var imageSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)sizeOffset, 4));
        var imageOffset = (int)sizeOffset + 4;
        if (imageOffset + imageSize > data.Length)
        {
            throw new InvalidDataException("KTX image data exceeds file size");
        }
        var imageData = data[imageOffset..(imageOffset + (int)imageSize)];

        const uint Astc2DCompressedBase = 0x93B0;
        const uint Astc2DSrgbBase = 0x93D0;
        if (glInternalFormat is >= Astc2DCompressedBase and <= 0x93BD)
        {
            var (bx, by) = AstcBlockSize(glInternalFormat - Astc2DCompressedBase);
            return DecodeFormat("ASTC", imageData, (int)width, (int)height, bx, by);
        }
        if (glInternalFormat is >= Astc2DSrgbBase and <= 0x93DD)
        {
            var (bx, by) = AstcBlockSize(glInternalFormat - Astc2DSrgbBase);
            return DecodeFormat("ASTC", imageData, (int)width, (int)height, bx, by);
        }

        return glInternalFormat switch
        {
            0x8058 => DecodeFormat("RGBA8", imageData, (int)width, (int)height),
            0x83F0 => DecodeFormat("BC1", imageData, (int)width, (int)height),
            0x83F3 => DecodeFormat("BC3", imageData, (int)width, (int)height),
            0x8D64 => DecodeFormat("ETC1", imageData, (int)width, (int)height),
            0x9274 => DecodeFormat("ETC2", imageData, (int)width, (int)height),
            0x9276 => DecodeFormat("ETC2A1", imageData, (int)width, (int)height),
            0x9278 => DecodeFormat("ETC2A8", imageData, (int)width, (int)height),
            _ => throw new NotSupportedException($"Unknown KTX format: 0x{glInternalFormat:X}"),
        };
    }

    private static (int BlockX, int BlockY) AstcBlockSize(uint index) => index switch
    {
        0 => (4, 4), 1 => (5, 4), 2 => (5, 5), 3 => (6, 5), 4 => (6, 6),
        5 => (8, 5), 6 => (8, 6), 7 => (8, 8), 8 => (10, 5), 9 => (10, 6),
        10 => (10, 8), 11 => (10, 10), 12 => (12, 10), 13 => (12, 12),
        _ => (4, 4),
    };

    /// <summary>Convert a raw ASTC container (astc_convert).</summary>
    public static ImageData ConvertAstc(byte[] data)
    {
        // The iOS client can store an ASTC-compressed PVR with an .astc suffix,
        // optionally prefixed by NeoX's four-byte ENON marker.
        var pvrOffset = PvrOffset(data);
        if (pvrOffset >= 0) return ConvertPvr(pvrOffset == 0 ? data : data[pvrOffset..]);
        if (data.Length < 16 || !data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x13, 0xAB, 0xA1, 0x5C }))
        {
            throw new InvalidDataException("Invalid raw ASTC header");
        }
        var blockX = data[4];
        var blockY = data[5];
        var width = data[7] | data[8] << 8 | data[9] << 16;
        var height = data[10] | data[11] << 8 | data[12] << 16;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            blockX is < 4 or > 12 || blockY is < 4 or > 12 || data[6] != 1)
            throw new InvalidDataException("Invalid or unsupported raw ASTC dimensions");
        return DecodeFormat("ASTC", data[16..], width, height, blockX, blockY);
    }

    /// <summary>
    /// Convert a DDS file using Pfim, with a fallback for DX10 BGRA/BGRX formats.
    /// </summary>
    /// <remarks>Volume textures return the first depth slice.</remarks>
    public static ImageData ConvertDds(byte[] data) => ConvertPfim(data);

    private static ImageData ConvertPfim(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var image = Pfimage.FromStream(stream);
            if (image.Compressed)
            {
                image.Decompress();
            }
            return FromPfimImage(image);
        }
        catch when (data.Length >= 132
                    && data.AsSpan(0, 4).SequenceEqual("DDS "u8)
                    && data.AsSpan(84, 4).SequenceEqual("DX10"u8)
                    && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(128, 4)) is 87 or 91 or 88 or 93)
        {
            return DdsDxgiFallback(data);
        }
    }

    private static ImageData FromPfimImage(IImage image)
    {
        var width = image.Width;
        var height = image.Height;
        var data = image.Data;
        var stride = image.Stride;

        switch (image.Format)
        {
            case ImageFormat.Rgb8:
            {
                var rgba = new byte[checked(width * height * 4)];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var gray = data[y * stride + x];
                        var dst = (y * width + x) * 4;
                        rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = gray;
                        rgba[dst + 3] = 255;
                    }
                }
                return new ImageData(width, height, rgba);
            }
            case ImageFormat.Rgba32:
            {
                var rgba = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var src = y * stride + x * 4;
                        var dst = (y * width + x) * 4;
                        rgba[dst] = data[src + 2];
                        rgba[dst + 1] = data[src + 1];
                        rgba[dst + 2] = data[src];
                        rgba[dst + 3] = data[src + 3];
                    }
                }
                return new ImageData(width, height, rgba);
            }
            case ImageFormat.Rgb24:
            {
                var rgba = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var src = y * stride + x * 3;
                        var dst = (y * width + x) * 4;
                        rgba[dst] = data[src + 2];
                        rgba[dst + 1] = data[src + 1];
                        rgba[dst + 2] = data[src];
                        rgba[dst + 3] = 255;
                    }
                }
                return new ImageData(width, height, rgba);
            }
            default:
                throw new NotSupportedException($"Pfim returned unsupported format {image.Format}");
        }
    }

    /// <summary>Ported from core/images.py _dds_dxgi_fallback.</summary>
    public static ImageData DdsDxgiFallback(byte[] data)
    {
        if (data.Length < 148 || !data.AsSpan(0, 4).SequenceEqual("DDS "u8))
        {
            throw new InvalidDataException("Not a DDS file");
        }
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (headerSize != 124)
        {
            throw new InvalidDataException($"Unsupported DDS header size: {headerSize}");
        }
        var height = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var width = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16, 4));
        if (!data.AsSpan(84, 4).SequenceEqual("DX10"u8))
        {
            throw new NotSupportedException("DDS fallback only handles DX10 DDS files");
        }

        var dxgiFormat = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(128, 4));
        var pixelData = data[148..];
        var expected = (long)width * height * 4;
        if (pixelData.Length < expected)
        {
            throw new InvalidDataException(
                $"DDS pixel data truncated for DXGI {dxgiFormat}: expected {expected}, got {pixelData.Length}");
        }

        if (dxgiFormat is 87 or 91 or 88 or 93) // B8G8R8A8 / B8G8R8X8 (UNORM/SRGB)
        {
            var bgra = pixelData[..(int)expected];
            if (dxgiFormat is 88 or 93)
            {
                bgra = (byte[])bgra.Clone();
                for (var i = 3; i < bgra.Length; i += 4)
                {
                    bgra[i] = 255;
                }
            }
            return ImageData.FromBgra((int)width, (int)height, bgra);
        }
        throw new NotSupportedException($"Unsupported DDS DXGI fallback format {dxgiFormat}");
    }

    /// <summary>
    /// Minimal PSD reader for 8-bit RGB/RGBA/grayscale images with raw or
    /// PackBits (RLE) channel data — the common case for game textures.
    /// </summary>
    public static ImageData ConvertPsd(byte[] data)
    {
        if (data.Length < 26 || !data.AsSpan(0, 4).SequenceEqual("8BPS"u8))
        {
            throw new InvalidDataException("Not a PSD file");
        }
        var version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
        if (version != 1)
        {
            throw new NotSupportedException($"Unsupported PSD version {version}");
        }
        var channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(12, 2));
        var height = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(14, 4));
        var width = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(18, 4));
        var depth = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(22, 2));
        var colorMode = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(24, 2));
        if (depth != 8 || channels is < 1 or > 4)
        {
            throw new NotSupportedException($"Unsupported PSD depth/channels: {depth}/{channels}");
        }

        var pos = 26;
        pos += 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)); // color mode data
        pos += 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)); // image resources
        pos += 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)); // layer/mask info
        if (pos + 2 > data.Length)
        {
            throw new InvalidDataException("Truncated PSD header");
        }
        var compression = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
        pos += 2;

        var planeSize = (long)width * height;
        var planes = new byte[channels][];
        if (compression == 0)
        {
            for (var c = 0; c < channels; c++)
            {
                if (pos + planeSize > data.Length)
                {
                    throw new InvalidDataException("Truncated PSD channel data");
                }
                planes[c] = data[pos..(int)(pos + planeSize)];
                pos += (int)planeSize;
            }
        }
        else if (compression == 1)
        {
            var rowCounts = new int[channels, height];
            for (var c = 0; c < channels; c++)
            {
                for (var y = 0; y < height; y++)
                {
                    rowCounts[c, y] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    pos += 2;
                }
            }
            for (var c = 0; c < channels; c++)
            {
                var plane = new byte[planeSize];
                for (var y = 0; y < height; y++)
                {
                    var end = pos + rowCounts[c, y];
                    DecodePackBits(data.AsSpan(pos, rowCounts[c, y]), plane.AsSpan((int)(y * width), (int)width));
                    pos = end;
                }
                planes[c] = plane;
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported PSD compression {compression}");
        }

        var rgba = new byte[planeSize * 4];
        for (long i = 0; i < planeSize; i++)
        {
            var dst = (int)(i * 4);
            switch (colorMode)
            {
                case 1: // grayscale
                    rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = planes[0][i];
                    break;
                case 3: // RGB
                    rgba[dst] = planes[0][i];
                    rgba[dst + 1] = planes[1][i];
                    rgba[dst + 2] = planes[2][i];
                    break;
                default:
                    throw new NotSupportedException($"Unsupported PSD color mode {colorMode}");
            }
            rgba[dst + 3] = channels == 4 ? planes[3][i] : (channels == 2 ? planes[1][i] : (byte)255);
        }
        return new ImageData((int)width, (int)height, rgba);
    }

    private static void DecodePackBits(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var src = 0;
        var dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            var header = (sbyte)input[src++];
            if (header >= 0)
            {
                var count = header + 1;
                for (var i = 0; i < count && src < input.Length && dst < output.Length; i++)
                {
                    output[dst++] = input[src++];
                }
            }
            else if (header != -128)
            {
                var count = 1 - header;
                if (src >= input.Length)
                {
                    break;
                }
                var value = input[src++];
                for (var i = 0; i < count && dst < output.Length; i++)
                {
                    output[dst++] = value;
                }
            }
        }
    }
}

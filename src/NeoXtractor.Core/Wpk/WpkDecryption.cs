using System.Buffers.Binary;
using System.Security.Cryptography;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Wpk;

/// <summary>
/// WPK/WPD1 payload stage-1 decoding helpers (core/wpk/decryption.py).
/// </summary>
public static class WpkDecryption
{
    public static byte[] DeriveKey(ulong length, byte t)
    {
        // Derive the 16-byte AES key used by WPD1 stage-1.
        var v10 = (byte)((t + (length & 0xFFFFFFFF)) & 0xFF);
        var v28 = (ulong)0x7C2E6B6A00000000UL
                  | (((length & 0xFFFFFFFF) << 8) & 0xFFFF0000)
                  | ((ulong)v10 << 8)
                  | (length % 0xFD);
        var v29 = (ulong)0x5C74656E00003630UL
                  | (((ulong)(v10 ^ 0x33) << 16) & 0xFFFFFFFF00FFFFFFUL)
                  | ((ulong)(v10 | 0x2E) << 24);

        var key = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(0, 8), v28);
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(8, 8), v29);
        return key;
    }

    /// <summary>AES-ECB decrypt the prefix aligned to 16-byte blocks; returns bytes processed.</summary>
    public static int AesDecryptPrefix(byte[] buf, int length, byte[] key16)
    {
        if (length <= 0)
        {
            return 0;
        }

        var done = length / 16 * 16;
        if (done <= 0)
        {
            return 0;
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key16;
        using var decryptor = aes.CreateDecryptor();
        var transformed = decryptor.TransformBlock(buf, 0, done, buf, 0);
        return transformed == done ? done : 0;
    }

    public static void XorOffset(byte[] buf, int offset, ulong want, ulong seed)
    {
        if (want <= 0)
        {
            return;
        }

        var mirrorLen = (ulong)Math.Min(offset, (long)want);
        for (ulong i = 0; i < mirrorLen; i++)
        {
            buf[offset + (int)i] ^= (byte)((seed + i + buf[(int)i]) & 0xFF);
        }

        for (ulong i = 0; i < want - mirrorLen; i++)
        {
            buf[offset + (int)mirrorLen + (int)i] ^= (byte)((seed + mirrorLen + i) & 0xFF);
        }
    }

    public static void XorLinear(byte[] buf, ulong want, ulong seed)
    {
        for (ulong i = 0; i < want; i++)
        {
            buf[(int)i] ^= (byte)((seed + i) & 0xFF);
        }
    }

    public static void HeaderDecode(byte[] buf)
    {
        var n = Math.Min(64, buf.Length);
        int i = 0, j = n - 1;
        while (i < j)
        {
            var bi = (byte)(buf[i] ^ 0x5A);
            var bj = (byte)(buf[j] ^ 0x5A);
            buf[i] = bj;
            buf[j] = bi;
            i += 1;
            j -= 1;
        }
        if (i == j && i >= 0)
        {
            buf[i] ^= 0x5A;
        }
    }

    /// <summary>
    /// Decode one payload using the WPD1 stage-1 rules.
    /// Returns (decodedBody, tag) on success, or null for unsupported variants.
    /// </summary>
    public static (byte[] Body, int Tag)? DecodePayloadStage1(byte[] payload, bool skipHeaderDecode = false) =>
        DecodePayloadStage1(payload.AsSpan(), skipHeaderDecode);

    private static (byte[] Body, int Tag)? DecodePayloadStage1(ReadOnlySpan<byte> payload, bool skipHeaderDecode)
    {
        if (payload.Length < 8)
        {
            return null;
        }

        var tag = BinaryPrimitives.ReadUInt16LittleEndian(payload[..2]);
        var p = payload[2];
        var t = payload[3];
        if (tag is not (0x4341 or 0x4350 or 0x4358))
        {
            return null;
        }
        var body = payload[8..].ToArray();
        var bodyLen = (ulong)body.Length;

        ulong prefixLen;
        if (bodyLen > 0 && p != 0 && p - 1 < 48)
        {
            prefixLen = Math.Min(bodyLen, (ulong)128 << (p - 1));
        }
        else if (bodyLen > 0 && p != 0)
        {
            prefixLen = bodyLen; // shift would overflow 32-bit; clamped by min anyway
        }
        else
        {
            prefixLen = 0;
        }

        var seed = (ulong)((t + bodyLen) & 0xFFFFFFFF);

        if (tag is 0x4341 or 0x4350)
        {
            var key = DeriveKey(bodyLen, t);
            var done = AesDecryptPrefix(body, (int)prefixLen, key);
            var remain = prefixLen > (ulong)done ? prefixLen - (ulong)done : 0;
            if (remain > 0)
            {
                XorOffset(body, done, remain, seed);
            }
        }
        else
        {
            XorLinear(body, prefixLen, seed);
        }

        if (!skipHeaderDecode)
        {
            HeaderDecode(body);
        }
        return (body, tag);
    }

    /// <summary>Best-effort wrapper; returns (data, decoded, tag).</summary>
    public static (byte[] Data, bool Decoded, int? Tag) TryDecodePayloadStage1(
        byte[] payload, string context = "", bool skipHeaderDecode = false)
    {
        var result = TryDecodeBody(payload, context, skipHeaderDecode);
        return result is { } decoded ? (decoded.Body, true, decoded.Tag) : (payload, false, null);
    }

    internal static (byte[] Body, int Tag)? TryDecodeBody(
        ReadOnlySpan<byte> payload, string context, bool skipHeaderDecode = false)
    {
        try
        {
            return DecodePayloadStage1(payload, skipHeaderDecode);
        }
        catch (Exception exc)
        {
            Log.Debug($"WPD1 stage1 failed{(context.Length > 0 ? " for " + context : "")}: {exc.Message}");
            return null;
        }
    }
}

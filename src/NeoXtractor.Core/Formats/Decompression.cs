using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Formats;

/// <summary>
/// Decompression and unpacking helpers, ported from core/npk/decompression.py.
/// </summary>
public static class Decompression
{
    // The ROTOR marker is a two-byte hint, so one false positive on a whole pack
    // can fail thousands of entries. Warn on the first few, then drop to debug.
    private const int RotorFailureWarningLimit = 3;
    private static int _rotorFailureCount;
    private static readonly Lock RotorFailureGate = new();

    [ThreadStatic]
    private static Rotor? _threadRotor;

    // Rotor.Decrypt resets its positions per call but evolves them in place, so a
    // rotor shared between decode workers would interleave their state.
    private static Rotor RotorInstance => _threadRotor ??= CreateRotor();

    /// <summary>Builds the rotor instance used by ROTOR-packed payloads (init_rotor).</summary>
    public static Rotor CreateRotor()
    {
        var asdfDn = "j2h56ogodh3se";
        var asdfDt = "=dziaq.";
        var asdfDf = "|os=5v7!\"-234";
        var asdfTm =
            string.Concat(Enumerable.Repeat(asdfDn, 4))
            + string.Concat(Enumerable.Repeat(asdfDt + asdfDn + asdfDf, 5))
            + "!"
            + "#"
            + string.Concat(Enumerable.Repeat(asdfDt, 7))
            + string.Concat(Enumerable.Repeat(asdfDf, 2))
            + "*"
            + "&"
            + "'";
        return new Rotor(asdfTm);
    }

    public static byte[] ZlibDecompress(byte[] data, uint expectedSize)
    {
        // ZLibStream handles both zlib-wrapped and (with RawZlib) raw streams; NPK uses zlib.
        using var input = new MemoryStream(data);
        using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] Lz4Decompress(byte[] data, uint uncompressedSize)
    {
        var output = new byte[uncompressedSize];
        var decoded = K4os.Compression.LZ4.LZ4Codec.Decode(data, 0, data.Length, output, 0, (int)uncompressedSize);
        if (decoded < 0)
        {
            throw new InvalidDataException("LZ4 block decompression failed.");
        }
        return output;
    }

    public static byte[] ZstdDecompress(byte[] data) => ZstdDecompress(data.AsSpan());

    internal static byte[] ZstdDecompress(ReadOnlySpan<byte> data)
    {
        var size = ZstdSharp.Decompressor.GetDecompressedSize(data);
        if (size > (ulong)Array.MaxLength)
        {
            throw new InvalidDataException($"Zstandard output is too large for a single buffer: {size} bytes.");
        }

        using var decompressor = new ZstdSharp.Decompressor();
        var output = GC.AllocateUninitializedArray<byte>((int)size);
        var written = decompressor.Unwrap(data, output);
        return written == output.Length ? output : output[..written];
    }

    public static byte[] StripNoneWrapper(byte[] data)
    {
        if (data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual("NONE"u8))
        {
            return data[4..];
        }
        return data;
    }

    public static bool CheckLz4Like(byte[] data) =>
        data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x27, 0xE3, 0x00, 0x01 });

    /// <summary>Decode the custom LZ4-like stream used by some payloads (unpack_lz4_like).</summary>
    public static byte[] UnpackLz4Like(byte[] data)
    {
        if (data.Length == 0)
        {
            return [];
        }

        var inPtr = 0;
        var outBuf = new List<byte>(data.Length * 2);
        var dataLen = data.Length;

        while (inPtr < dataLen)
        {
            var token = data[inPtr];
            inPtr += 1;

            var literalLen = token >> 4;
            var matchLen = token & 0x0F;

            if (literalLen == 15)
            {
                while (inPtr < dataLen)
                {
                    var byteVal = data[inPtr];
                    inPtr += 1;
                    literalLen += byteVal;
                    if (byteVal != 0xFF)
                    {
                        break;
                    }
                }
            }

            if (inPtr + literalLen > dataLen)
            {
                break;
            }

            outBuf.AddRange(data.AsSpan(inPtr, literalLen));
            inPtr += literalLen;

            if (inPtr >= dataLen || inPtr + 2 > dataLen)
            {
                break;
            }

            var offset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(inPtr, 2));
            inPtr += 2;

            if (matchLen == 15)
            {
                while (inPtr < dataLen)
                {
                    var byteVal = data[inPtr];
                    inPtr += 1;
                    matchLen += byteVal;
                    if (byteVal != 0xFF)
                    {
                        break;
                    }
                }
            }

            matchLen += 4;

            var startPos = outBuf.Count - offset;
            if (startPos < 0)
            {
                break;
            }

            for (var i = 0; i < matchLen; i++)
            {
                if (startPos + i >= outBuf.Count)
                {
                    break;
                }
                outBuf.Add(outBuf[startPos + i]);
            }
        }

        return outBuf.ToArray();
    }

    public static bool CheckNxs3(byte[] data) =>
        data.Length >= 8 && (data.AsSpan(0, 8).SequenceEqual("NXS3\x03\x00\x00\x01"u8)
            || data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x4E, 0x58, 0x5A, 0x00, 0x47, 0x38, 0x36, 0x00 }));

    public static bool CheckRotor(byte[] data) =>
        data.Length >= 2 && (data[0] == 0x1D && data[1] == 0x04 || data[0] == 0x15 && data[1] == 0x23);

    /// <summary>Report a failed unpack_rotor attempt without flooding the log.</summary>
    public static string LogRotorFailure(string context, Exception exc)
    {
        int count;
        lock (RotorFailureGate)
        {
            count = ++_rotorFailureCount;
        }
        var message = $"ROTOR unpack failed for {context}: {exc.Message}";
        if (count <= RotorFailureWarningLimit)
        {
            Log.Warning(message);
        }
        else
        {
            Log.Debug($"{message} (failure #{count})");
        }
        return message;
    }

    public static bool CheckStzb(byte[] data) =>
        data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual("STZB"u8);

    /// <summary>Unpacks ROTOR decryption with zlib decompression (unpack_rotor).</summary>
    public static byte[] UnpackRotor(byte[] data)
    {
        var decrypted = RotorInstance.Decrypt(data);
        var decompressed = ZlibDecompress(decrypted, 0);
        return ReverseString(decompressed);
    }

    public static byte[] UnpackStzb(byte[] data)
    {
        if (data.Length < 16 || !data.AsSpan(0, 4).SequenceEqual("STZB"u8))
        {
            return data;
        }

        var encryptedLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var xorKey = new byte[] { 0x8E, 0x50, 0x9F, 0xE8, 0x59, 0x67, 0x91, 0xFB };
        var encryptedData = data.AsSpan(16, (int)Math.Min(encryptedLen, data.Length - 16));
        var decrypted = new byte[encryptedData.Length];
        for (var i = 0; i < encryptedData.Length; i++)
        {
            decrypted[i] = (byte)(encryptedData[i] ^ xorKey[i % xorKey.Length]);
        }
        return decrypted;
    }

    private static byte[] ReverseString(byte[] s)
    {
        var spin = new byte[s.Length];
        var head = Math.Min(128, s.Length);
        for (var i = 0; i < head; i++)
        {
            spin[i] = (byte)(s[i] ^ 154);
        }
        s.AsSpan(head).CopyTo(spin.AsSpan(head));
        Array.Reverse(spin);
        return spin;
    }

    /// <summary>
    /// Raw RSA public-key operation m = sig^e mod n with PKCS#1 v1.5 padding check
    /// (rsa_public_decrypt in decompression.py).
    /// </summary>
    public static byte[] RsaPublicDecrypt(byte[] signature, BigInteger modulus, BigInteger exponent)
    {
        var k = (int)((modulus.GetBitLength() + 7) / 8);
        if (signature.Length != k)
        {
            throw new InvalidDataException("Signature length does not match key size");
        }

        var sigInt = new BigInteger(signature, isUnsigned: true, isBigEndian: true);
        var mInt = BigInteger.ModPow(sigInt, exponent, modulus);
        var decrypted = mInt.ToByteArray(isUnsigned: true, isBigEndian: true);

        // Left-pad to k bytes.
        if (decrypted.Length < k)
        {
            var padded = new byte[k];
            decrypted.CopyTo(padded, k - decrypted.Length);
            decrypted = padded;
        }

        if (decrypted[0] != 0x00 || decrypted[1] != 0x01)
        {
            throw new InvalidDataException("Incorrect padding");
        }

        var paddingEnd = Array.IndexOf(decrypted, (byte)0x00, 2);
        if (paddingEnd < 0)
        {
            throw new InvalidDataException("Padding end not found");
        }

        return decrypted[(paddingEnd + 1)..];
    }

    private static byte[] UnpackNxs3Old(byte[] data)
    {
        const string pemKey =
            "-----BEGIN RSA PUBLIC KEY-----\n" +
            "MIGJAoGBAOZAaZe2qB7dpT9Y8WfZIdDv+ooS1HsFEDW2hFnnvcuFJ4vIuPgKhISm\n" +
            "pY4/jT3aipwPNVTjM6yHbzOLhrnGJh7Ec3CQG/FZu6VKoCqVEtCeh15hjcu6QYtn\n" +
            "YWIEf8qgkylqsOQ3IIn76udV6m0AWC2jDlmLeRcR04w9NNw7+9t9AgMBAAE=\n" +
            "-----END RSA PUBLIC KEY-----";
        var (n, e) = Pkcs1PemParser.Parse(pemKey);
        return Nxs3Logic(data, n, e, 128);
    }

    private static byte[] UnpackNxsNew(byte[] data)
    {
        const string pemKey =
            "-----BEGIN RSA PUBLIC KEY-----\n" +
            "MIICCgKCAgEAu5/HBdUwY37hJbm3ri9h/fHJqsx6PeLTEqP2tIYoV3+qn0lI4Kht\n" +
            "wi03S2wf6CrwWXuf8Dp4L/MRsFi/Cxqe53m6Dhx8Zy9nzStaBUzp0DeL/M+HWI+r\n" +
            "fDUPybKfJx9qlTNxUyvIQZkSh83YdkhVC4pqiOt0nGCS44Xs88DEkYOjRydLa4uK\n" +
            "JQIZAuUSsC5Cu9FjBzGHW3Pc9ene9HJai+8ipvi8bhLc1hnvlER7GtzQce/Ubjq2\n" +
            "D79KXLCjZKYr0L+9h7hfOQk+R2VqVthRvuf2ql9H13Wbnukm6ijg8+mamB6esNTo\n" +
            "OPdjQkuMj5wUEfPqRK3GZibW92QilOvFt9cx0JBjjs3k8ax7u9iOnsVEqUqgX9bE\n" +
            "FoZiwUfV1wJAcfEzJqJ4/wMe8FIV35Pg9UE/tQ4M9YX+PDUTnaWXksK8kDqa96NG\n" +
            "d9xqy+MntsUcKf7UsEExtkm6GDxtpIokUYplUAMPQDo/04eBOP6J5YdjOv2Dxjd5\n" +
            "OM832KIu1uYdO81xRGmyiSsavtzkQJbePWVFq1iW/1+nmaodzgi/esbLFM5T6xan\n" +
            "iOvQK1rRaJgE2NdU0EOAOhDAJu+1JfiB60nJw20gSM6Wl3s9N+UmXrR+xJxxcgnK\n" +
            "P0VB60qOgnlYmNwld5muJazI9P7sbtFRuEVLoN5Y+P9PCIXQ/RrZVLMCAwEAAQ==\n" +
            "-----END RSA PUBLIC KEY-----";
        var (n, e) = Pkcs1PemParser.Parse(pemKey);
        var decrypted = Nxs3Logic(data, n, e, 512);

        if (decrypted.Length >= 4 && decrypted.AsSpan(0, 4).SequenceEqual(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }))
        {
            return ZstdDecompress(decrypted);
        }
        return decrypted;
    }

    private static byte[] Nxs3Logic(byte[] data, BigInteger modulus, BigInteger exponent, int size)
    {
        var wrappedKey = RsaPublicDecrypt(data[20..(20 + size)], modulus, exponent);
        if (wrappedKey.Length != 4)
        {
            throw new InvalidDataException("Decryption of the encrypted key failed.");
        }

        var ephemeralKey = BinaryPrimitives.ReadUInt32LittleEndian(wrappedKey);

        var payload = data[(20 + size)..];
        var decrypted = new byte[payload.Length];
        uint key = ephemeralKey;
        for (var i = 0; i < payload.Length; i++)
        {
            decrypted[i] = (byte)(payload[i] ^ ((key >> (i % 4 * 8)) & 0xFF));
            if (i % 4 == 3)
            {
                var ror = (key >> 19) | ((key << 13) & 0xFFFFFFFF);
                key = ror + ((ror << 2) & 0xFFFFFFFF) + 0xE6546B64;
            }
        }

        return decrypted;
    }

    public static byte[] UnpackNxs3(byte[] data)
    {
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual("NXS3\x03\x00\x00\x01"u8))
        {
            return UnpackNxs3Old(data);
        }
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x4E, 0x58, 0x5A, 0x00, 0x47, 0x38, 0x36, 0x00 }))
        {
            return UnpackNxsNew(data);
        }
        return data;
    }
}

/// <summary>
/// Minimal PKCS#1 RSAPublicKey PEM parser: extracts modulus and exponent
/// as big integers (replacement for cryptography's load_pem_public_key).
/// </summary>
public static class Pkcs1PemParser
{
    public static (BigInteger Modulus, BigInteger Exponent) Parse(string pem)
    {
        var base64 = new StringBuilder();
        foreach (var line in pem.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("-----"))
            {
                continue;
            }
            base64.Append(trimmed);
        }

        var der = Convert.FromBase64String(base64.ToString());
        var reader = new DerReader(der);

        reader.ExpectTag(0x30); // SEQUENCE
        var sequence = reader.ReadLengthPrefixed();
        var inner = new DerReader(sequence);

        inner.ExpectTag(0x02); // INTEGER modulus
        var modulus = inner.ReadInteger();
        inner.ExpectTag(0x02); // INTEGER exponent
        var exponent = inner.ReadInteger();
        return (modulus, exponent);
    }

    private sealed class DerReader
    {
        private readonly byte[] _data;
        private int _pos;

        public DerReader(byte[] data) => _data = data;

        public byte PeekTag() => _data[_pos];

        public void ExpectTag(byte tag)
        {
            if (_data[_pos] != tag)
            {
                throw new InvalidDataException($"Unexpected DER tag 0x{_data[_pos]:X2}, expected 0x{tag:X2}");
            }
            _pos++;
        }

        public int ReadLength()
        {
            var first = _data[_pos++];
            if (first < 0x80)
            {
                return first;
            }
            var lengthBytes = first & 0x7F;
            var length = 0;
            for (var i = 0; i < lengthBytes; i++)
            {
                length = (length << 8) | _data[_pos++];
            }
            return length;
        }

        public byte[] ReadLengthPrefixed()
        {
            var length = ReadLength();
            var slice = _data[_pos..(_pos + length)];
            _pos += length;
            return slice;
        }

        public BigInteger ReadInteger()
        {
            var length = ReadLength();
            var value = _data[_pos..(_pos + length)];
            _pos += length;
            return new BigInteger(value, isUnsigned: true, isBigEndian: true);
        }
    }
}

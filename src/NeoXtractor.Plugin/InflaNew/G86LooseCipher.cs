using System.Buffers.Binary;

namespace NeoXtractor.Plugin.InflaNew;

public static class G86LooseCipher
{
    private const uint InitialKey = 0x18b7a467;

    public static byte[] Decode(ReadOnlySpan<byte> data)
    {
        var output = data.ToArray();
        var words = data.Length / 4;
        var key = InitialKey;
        for (var i = 0; i < words; i++)
        {
            var cipher = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4, 4));
            var plain = ~(key ^ BitOperationsRotateLeft(cipher, i & 31));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), plain);
            key = plain;
        }

        for (var j = 0; j < data.Length % 4; j++)
        {
            int b = data[words * 4 + j];
            var rotated = j == 0 ? b : ((b >> (8 - j)) | (b << j)) & 0xff;
            output[words * 4 + j] = (byte)(~(key >> (8 * j)) ^ rotated);
        }
        return output;
    }

    private static uint BitOperationsRotateLeft(uint value, int count) =>
        count == 0 ? value : (value << count) | (value >> (32 - count));
}

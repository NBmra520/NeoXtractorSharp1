using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Hashing;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Plugin.IdentityV.Id5Mapping;

/// <summary>
/// Reader for the bundled ``NXTR`` path index (id5mapping/paths/path_restore.py).
/// The file is an NXZ1 container; its payload is the NXTR table and pools.
/// Index format: xxh32(relative path, seed 163) -> original vfs path.
/// </summary>
public sealed class PathHashIndex : IVfsPathIndex
{
    private const uint Empty = 0xFFFFFFFF;
    private const int HeaderLength = 8 + 18 * 4; // "<8s18I"
    public const uint SeedKey = 163;
    public const uint SeedItem = 16361;

    private readonly byte[] _data;
    private readonly ushort[] _dtab;
    private readonly uint[] _slotRec;
    private readonly ushort[] _slotGid;
    private readonly ushort[] _slotDir;
    private readonly uint[] _ngtab;
    private readonly uint[] _didx;
    private readonly byte[] _pbuf;
    private readonly byte[] _ebuf;
    private readonly uint[] _ovfKey;
    private readonly ushort[] _ovfDir;
    private readonly uint[] _ovfOff;

    public uint N { get; }
    public uint M { get; }
    public uint BucketCount { get; }
    public uint SeedG { get; }
    public uint SeedF { get; }
    public uint OverflowCount { get; }
    public uint BuildTime { get; }

    public PathHashIndex(string path)
    {
        _data = NxzContainer.Decompress(File.ReadAllBytes(path));
        if (_data.Length < HeaderLength || !_data.AsSpan(0, 4).SequenceEqual("NXTR"u8))
        {
            throw new InvalidDataException($"Unsupported path index format: {path}");
        }

        static uint U32(byte[] data, int field) =>
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8 + field * 4, 4));
        N = U32(_data, 0);
        M = U32(_data, 1);
        BucketCount = U32(_data, 2);
        SeedG = U32(_data, 3);
        SeedF = U32(_data, 4);
        // 5: groups, 6: dir_count
        OverflowCount = U32(_data, 7);
        var dtabOff = U32(_data, 8);
        var slotOff = U32(_data, 9);
        var gidOff = U32(_data, 10);
        var dirOff = U32(_data, 11);
        var ngtOff = U32(_data, 12);
        var didxOff = U32(_data, 13);
        var pbufOff = U32(_data, 14);
        var ebufOff = U32(_data, 15);
        var ovfOff = U32(_data, 16);
        BuildTime = U32(_data, 17);

        _dtab = ReadUInt16Array(_data, dtabOff, slotOff);
        _slotRec = ReadUInt32Array(_data, slotOff, gidOff);
        _slotGid = ReadUInt16Array(_data, gidOff, dirOff);
        _slotDir = ReadUInt16Array(_data, dirOff, ngtOff);
        _ngtab = ReadUInt32Array(_data, ngtOff, didxOff);
        _didx = ReadUInt32Array(_data, didxOff, pbufOff);
        _pbuf = _data[(int)pbufOff..(int)ebufOff];
        _ebuf = _data[(int)ebufOff..(int)ovfOff];

        var end = ovfOff + 4 * OverflowCount;
        _ovfKey = ReadUInt32Array(_data, ovfOff, end);
        _ovfDir = ReadUInt16Array(_data, end, end + 2 * OverflowCount);
        _ovfOff = ReadUInt32Array(_data, end + 2 * OverflowCount, end + 6 * OverflowCount);
    }

    private static uint[] ReadUInt32Array(byte[] data, uint start, uint end)
    {
        var count = (int)(end - start) / 4;
        var result = new uint[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)start + i * 4, 4));
        }
        return result;
    }

    private static ushort[] ReadUInt16Array(byte[] data, uint start, uint end)
    {
        var count = (int)(end - start) / 2;
        var result = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)start + i * 2, 2));
        }
        return result;
    }

    private static ReadOnlySpan<byte> CString(byte[] buf, int offset)
    {
        if (offset < 0 || offset >= buf.Length)
        {
            return [];
        }
        var end = Array.IndexOf(buf, (byte)0, offset);
        if (end < 0)
        {
            end = buf.Length;
        }
        return buf.AsSpan(offset, end - offset);
    }

    public static uint Xxh32(byte[] data, uint seed) =>
        XxHash.Hash32(data, seed);

    private string? LookupPath(uint dirId, uint gid, uint offset, uint? item)
    {
        var dir = CString(_pbuf, (int)_didx[dirId]);
        var first = CString(_ebuf, (int)_ngtab[gid] + 1);
        var prefix = first[..Math.Min(first.Length, _ebuf[(int)offset])];
        var tail = CString(_ebuf, (int)offset + 1);
        var length = checked(dir.Length + prefix.Length + tail.Length);
        Span<byte> path = length <= 512 ? stackalloc byte[length] : new byte[length];
        dir.CopyTo(path);
        prefix.CopyTo(path[dir.Length..]);
        tail.CopyTo(path[(dir.Length + prefix.Length)..]);

        if (item is { } expected)
        {
            var relative = path[(path.IndexOf((byte)'/') + 1)..];
            // Preserve the decoder's replacement characters for malformed UTF-8.
            var actual = Utf8.IsValid(relative)
                ? XxHash.Hash32(relative, SeedItem)
                : XxHash.Hash32(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(relative)), SeedItem);
            if (actual != expected)
            {
                return null;
            }
        }
        return Encoding.UTF8.GetString(path);
    }

    private uint OverflowGid(int index)
    {
        var offset = _ovfOff[index];
        int lo = 0, hi = _ngtab.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_ngtab[mid] <= offset)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return (uint)lo;
    }

    /// <summary>Return the path whose double hash is (key, item), else null.</summary>
    public string? Lookup(uint key, uint? item)
    {
        Span<byte> keyBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        var g = XxHash.Hash32(keyBytes, SeedG);
        var f = XxHash.Hash32(keyBytes, SeedF);
        var bucket = g % BucketCount;
        var slot = (g % M + _dtab[bucket] * (f % M) % M) % M;
        var offset = _slotRec[slot];
        if (offset != Empty && LookupPath(_slotDir[slot], _slotGid[slot], offset, item) is { } match)
        {
            return match;
        }

        int low = 0, high = (int)OverflowCount;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (_ovfKey[mid] < key)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }
        while (low < OverflowCount && _ovfKey[low] == key)
        {
            if (LookupPath(_ovfDir[low], OverflowGid(low), _ovfOff[low], item) is { } path)
            {
                return path;
            }
            low += 1;
        }
        return null;
    }
}

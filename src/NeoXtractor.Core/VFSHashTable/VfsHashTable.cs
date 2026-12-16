using System.Buffers.Binary;

namespace NeoXtractor.Core.VFSHashTable;

/// <summary>An entry name hash, its optional collision check, and the stored entry MD5.</summary>
public readonly record struct VfsHashRow(uint Key, uint? Item, string Md5);

/// <summary>Reads THFB VFS tables, including THY and THX files with this layout.</summary>
public static class VfsHashTable
{
    private const int NameRecordSize = 32;
    private const int HashSize = sizeof(uint);

    /// <summary>Reads the name-key to entry-MD5 map without opening a companion table.</summary>
    public static Dictionary<uint, string> ReadKeys(string tablePath)
    {
        var table = File.ReadAllBytes(tablePath);
        ReadNameVectors(table, tablePath, out var records, out var keys);

        var result = new Dictionary<uint, string>(keys.Length / HashSize);
        for (var i = 0; i < keys.Length / HashSize; i++)
        {
            var key = ReadUInt32(keys, i * HashSize);
            // The final occurrence of a duplicate key is authoritative even
            // when it has no corresponding name record.
            if (i < records.Length / NameRecordSize)
            {
                result[key] = ReadMd5(records, i);
            }
            else
            {
                result.Remove(key);
            }
        }
        return result;
    }

    /// <summary>Pairs name records with item hashes in the THH companion by ordinal.</summary>
    /// <param name="tablePath">A THFB name table containing keys and entry MD5 values.</param>
    /// <param name="itemPath">Its THFB item-hash table, or the sibling .thh when omitted.</param>
    public static List<VfsHashRow> ReadRows(string tablePath, string? itemPath = null)
    {
        var table = OpenRows(tablePath, itemPath);
        var rows = new List<VfsHashRow>(table.Count);
        for (var i = 0; i < table.Count; i++)
        {
            rows.Add(new VfsHashRow(table.Key(i), table.Item(i), Convert.ToHexStringLower(table.Md5(i))));
        }
        return rows;
    }

    internal readonly ref struct RowTable(ReadOnlySpan<byte> records, ReadOnlySpan<byte> keys, ReadOnlySpan<byte> items)
    {
        private readonly ReadOnlySpan<byte> _records = records;
        private readonly ReadOnlySpan<byte> _keys = keys;
        private readonly ReadOnlySpan<byte> _items = items;

        public int Count => Math.Min(_records.Length / NameRecordSize, _keys.Length / HashSize);
        public uint Key(int i) => ReadUInt32(_keys, i * HashSize);
        public uint? Item(int i) => i < _items.Length / HashSize ? ReadUInt32(_items, i * HashSize) : null;
        public ReadOnlySpan<byte> Md5(int i) => _records.Slice(i * NameRecordSize + 16, 16);
    }

    internal static RowTable OpenRows(string tablePath, string? itemPath = null)
    {
        var table = File.ReadAllBytes(tablePath);
        ReadNameVectors(table, tablePath, out var records, out var keys);

        itemPath ??= Path.ChangeExtension(tablePath, ".thh");
        var itemTable = File.ReadAllBytes(itemPath);
        var itemParent = ReadParent(itemTable, itemPath);
        var items = ReadVector(itemTable, FollowField(itemTable, itemParent, 0), HashSize);

        return new RowTable(records, keys, items);
    }

    private static void ReadNameVectors(ReadOnlySpan<byte> table, string path,
        out ReadOnlySpan<byte> records, out ReadOnlySpan<byte> keys)
    {
        var parent = ReadParent(table, path);
        records = ReadVector(table, FollowField(table, parent, 0), NameRecordSize);
        var keyNode = FollowField(table, parent, 1);
        keys = ReadVector(table, FollowField(table, keyNode, 0), HashSize);
    }

    private static int ReadParent(ReadOnlySpan<byte> table, string path)
    {
        if (table.Length < 12 || !table[..4].SequenceEqual("THFB"u8))
        {
            throw new InvalidDataException($"Not a THFB hash table: {path}");
        }

        // THFB adds an eight-byte envelope before the FlatBuffer root offset.
        return FollowField(table, FollowOffset(table, 8), 1);
    }

    private static int FollowField(ReadOnlySpan<byte> data, int node, int field)
    {
        var vtable = (long)node - ReadInt32(data, node);
        var size = ReadUInt16(data, vtable);
        var fieldIndex = 4 + field * sizeof(ushort);
        if (fieldIndex + sizeof(ushort) > size)
        {
            throw new InvalidDataException("Missing THFB table field.");
        }

        var offset = ReadUInt16(data, vtable + fieldIndex);
        if (offset == 0)
        {
            throw new InvalidDataException("Missing THFB table field.");
        }
        return FollowOffset(data, (long)node + offset);
    }

    private static int FollowOffset(ReadOnlySpan<byte> data, long address)
    {
        var offset = ReadUInt32(data, address);
        var target = address + offset;
        if (offset == 0 || target >= data.Length)
        {
            throw new InvalidDataException("Invalid THFB relative offset.");
        }
        return (int)target;
    }

    private static ReadOnlySpan<byte> ReadVector(ReadOnlySpan<byte> data, int address, int width)
    {
        var count = ReadUInt32(data, address);
        return Slice(data, (long)address + sizeof(uint), (long)count * width);
    }

    private static string ReadMd5(ReadOnlySpan<byte> records, int index) =>
        Convert.ToHexStringLower(records.Slice(index * NameRecordSize + 16, 16));

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, long offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(Slice(data, offset, sizeof(ushort)));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, long offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(Slice(data, offset, sizeof(uint)));

    private static int ReadInt32(ReadOnlySpan<byte> data, long offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(Slice(data, offset, sizeof(int)));

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, long offset, long length)
    {
        if (offset < 0 || length > data.Length - offset)
        {
            throw new InvalidDataException("THFB table extends beyond the end of the file.");
        }
        return data.Slice((int)offset, (int)length);
    }
}

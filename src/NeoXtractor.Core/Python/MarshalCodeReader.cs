using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace NeoXtractor.Core.Python;

/// <summary>
/// Minimal CPython marshal reader, used to recover the original source path
/// (co_filename) of compiled modules. Supports Python 2, 3.8–3.10 and 3.11+.
/// </summary>
public static class MarshalCodeReader
{
    private enum Layout { Py311, Py38, Py2 }

    private sealed class MarshalCodeObject
    {
        public string? Filename { get; set; }
        public IReadOnlyList<object?>? Constants { get; set; }
    }

    /// <summary>Reads the constants of a complete module without evaluating its bytecode.</summary>
    public static IReadOnlyList<object?> ReadModuleConstants(byte[] data, string expectedFilename)
    {
        var reader = new Reader(data, Layout.Py311);
        if (reader.ReadObject() is not MarshalCodeObject { Filename: { } filename, Constants: { } constants } ||
            reader.Position != data.Length || filename.Replace('\\', '/') != expectedFilename)
            throw new InvalidDataException("Unexpected Python module or code layout.");
        return constants;
    }

    /// <summary>Return the top-level co_filename, or null when the dump cannot be parsed.</summary>
    public static string? ReadFilename(byte[] data)
    {
        if (data.Length < 2 || (data[0] & 0x7F) != 'c')
        {
            return null;
        }

        string? candidate = null;
        foreach (var layout in Enum.GetValues<Layout>())
        {
            try
            {
                var reader = new Reader(data, layout);
                if (reader.ReadObject() is MarshalCodeObject { Filename: { } name })
                {
                    if (reader.Position == data.Length)
                    {
                        return name;
                    }
                    // Preserve the previous Python 3 fallback for dumps with trailing data.
                    if (layout != Layout.Py2)
                    {
                        candidate ??= name;
                    }
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
            {
                // Try the next code-object layout.
            }
        }
        return candidate;
    }

    /// <summary>Read a complete modern code object with caller-provided type tags.</summary>
    public static string? ReadExactModernFilename(byte[] data, Func<char, char> mapTag)
    {
        if (data.Length < 2 || mapTag((char)(data[0] & 0x7F)) != 'c')
        {
            return null;
        }

        try
        {
            var reader = new Reader(data, Layout.Py311, mapTag);
            return reader.ReadObject() is MarshalCodeObject { Filename: { Length: > 0 } filename }
                && reader.Position == data.Length ? filename : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    private sealed class Reader
    {
        private readonly byte[] _data;
        private readonly Layout _layout;
        private readonly Func<char, char>? _mapTag;
        private readonly List<byte[]> _interned = [];
        private readonly List<object?> _refs = [];
        private int _position;

        public Reader(byte[] data, Layout layout, Func<char, char>? mapTag = null)
        {
            _data = data;
            _layout = layout;
            _mapTag = mapTag;
        }

        public int Position => _position;

        public object? ReadObject(int depth = 0)
        {
            if (depth >= 512)
            {
                throw new InvalidDataException("Marshal nesting exceeds the supported depth.");
            }
            var typeByte = ReadByte();
            var hasRef = (typeByte & 0x80) != 0;
            var type = (char)(typeByte & 0x7F);
            type = _mapTag?.Invoke(type) ?? type;
            switch (type)
            {
                case '0': // TYPE_NULL, dict terminator
                    return null;
                case 'N': // None
                    return Track(hasRef, null);
                case 'F':
                    return Track(hasRef, false);
                case 'T':
                    return Track(hasRef, true);
                case 'S':
                    return Track(hasRef, new object());
                case '.':
                    return Track(hasRef, new object());
                case 'i':
                    return Track(hasRef, (long)ReadInt32());
                case 'I':
                    return Track(hasRef, ReadInt64());
                case 'l':
                {
                    var digits = ReadInt32();
                    var count = Math.Abs((long)digits) * 2;
                    if (count > _data.Length - _position)
                    {
                        throw new InvalidDataException("Invalid marshal long integer length.");
                    }
                    var raw = ReadBytes((int)count);
                    return Track(hasRef, new BigInteger(raw, isUnsigned: false, isBigEndian: false));
                }
                case 'f':
                {
                    var length = ReadByte();
                    var text = Encoding.ASCII.GetString(ReadBytes(length));
                    return Track(hasRef, double.TryParse(text, out var value) ? value : 0d);
                }
                case 'g':
                {
                    var raw = ReadBytes(8);
                    return Track(hasRef, BitConverter.Int64BitsToDouble(
                        BinaryPrimitives.ReadInt64LittleEndian(raw)));
                }
                case 'x':
                {
                    var real = ReadLegacyFloat();
                    var imaginary = ReadLegacyFloat();
                    return Track(hasRef, (real, imaginary));
                }
                case 'y':
                {
                    var real = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8)));
                    var imaginary = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8)));
                    return Track(hasRef, (real, imaginary));
                }
                case 's':
                case 't':
                case 'u':
                case 'a':
                case 'A':
                {
                    var length = (int)ReadUInt32();
                    var raw = ReadBytes(length);
                    if (type is 's' or 't')
                    {
                        if (type == 't' && _layout == Layout.Py2)
                        {
                            _interned.Add(raw);
                        }
                        return Track(hasRef, raw);
                    }
                    return Track(hasRef, Encoding.UTF8.GetString(raw));
                }
                case 'z':
                case 'Z':
                {
                    var length = ReadByte();
                    return Track(hasRef, Encoding.UTF8.GetString(ReadBytes(length)));
                }
                case '(':
                case ')':
                {
                    var count = type == '(' ? ReadCollectionCount() : ReadByte();
                    var items = new List<object?>(count);
                    if (hasRef)
                    {
                        _refs.Add(items);
                    }
                    for (var i = 0; i < count; i++)
                    {
                        items.Add(ReadObject(depth + 1));
                    }
                    return items;
                }
                case '[':
                {
                    var count = ReadCollectionCount();
                    var items = new List<object?>(count);
                    if (hasRef)
                    {
                        _refs.Add(items);
                    }
                    for (var i = 0; i < count; i++)
                    {
                        items.Add(ReadObject(depth + 1));
                    }
                    return items;
                }
                case '{':
                {
                    var items = new List<object?>();
                    if (hasRef)
                    {
                        _refs.Add(items);
                    }
                    while (true)
                    {
                        var key = ReadObject(depth + 1);
                        if (key is null)
                        {
                            break;
                        }
                        items.Add(key);
                        items.Add(ReadObject(depth + 1));
                    }
                    return items;
                }
                case '<':
                case '>':
                {
                    var count = ReadCollectionCount();
                    var items = new List<object?>(count);
                    if (hasRef)
                    {
                        _refs.Add(items);
                    }
                    for (var i = 0; i < count; i++)
                    {
                        items.Add(ReadObject(depth + 1));
                    }
                    return items;
                }
                case ':': // Slice, added in Python 3.14.
                {
                    var parts = new object?[3];
                    Track(hasRef, parts);
                    for (var i = 0; i < parts.Length; i++)
                    {
                        parts[i] = ReadObject(depth + 1);
                    }
                    return parts;
                }
                case 'c':
                {
                    var code = new MarshalCodeObject();
                    if (hasRef)
                    {
                        _refs.Add(code);
                    }
                    ReadInt32(); // argcount
                    if (_layout != Layout.Py2)
                    {
                        ReadInt32(); // posonlyargcount
                        ReadInt32(); // kwonlyargcount
                    }
                    if (_layout != Layout.Py311)
                    {
                        ReadInt32(); // nlocals
                    }
                    ReadInt32(); // stacksize
                    ReadInt32(); // flags
                    ReadObject(depth + 1); // code
                    var constants = ReadObject(depth + 1);
                    if (depth == 0) code.Constants = constants as IReadOnlyList<object?>;
                    ReadObject(depth + 1); // names
                    if (_layout != Layout.Py311)
                    {
                        ReadObject(depth + 1); // varnames
                        ReadObject(depth + 1); // freevars
                        ReadObject(depth + 1); // cellvars
                    }
                    else
                    {
                        ReadObject(depth + 1); // localsplusnames
                        ReadObject(depth + 1); // localspluskinds
                    }
                    var filename = ReadObject(depth + 1);
                    code.Filename = filename is byte[] path && _layout == Layout.Py2
                        ? Encoding.UTF8.GetString(path)
                        : filename as string;
                    ReadObject(depth + 1); // name
                    if (_layout == Layout.Py311)
                    {
                        ReadObject(depth + 1); // qualname
                    }
                    ReadInt32(); // firstlineno
                    ReadObject(depth + 1); // linetable / lnotab
                    if (_layout == Layout.Py311)
                    {
                        ReadObject(depth + 1); // exceptiontable
                    }
                    return code;
                }
                case 'R' when _layout == Layout.Py2:
                {
                    var index = ReadUInt32();
                    return index < _interned.Count ? _interned[(int)index]
                        : throw new InvalidDataException("Invalid marshal string reference.");
                }
                case 'r':
                {
                    var index = (int)ReadUInt32();
                    if (index < 0 || index >= _refs.Count)
                    {
                        throw new InvalidDataException("Invalid marshal reference");
                    }
                    return _refs[index];
                }
                default:
                    throw new InvalidDataException($"Unsupported marshal type '{type}'");
            }
        }

        private int ReadCollectionCount()
        {
            var count = ReadInt32();
            return count >= 0 && count <= _data.Length - _position ? count
                : throw new InvalidDataException("Invalid marshal collection length.");
        }

        private object? Track(bool hasRef, object? value)
        {
            if (hasRef)
            {
                _refs.Add(value);
            }
            return value;
        }

        private double ReadLegacyFloat()
        {
            var length = ReadByte();
            var text = Encoding.ASCII.GetString(ReadBytes(length));
            return double.TryParse(text, out var value) ? value : 0d;
        }

        private byte ReadByte()
        {
            if (_position >= _data.Length)
            {
                throw new EndOfStreamException("Truncated marshal data");
            }
            return _data[_position++];
        }

        private byte[] ReadBytes(int count)
        {
            if (count < 0 || count > _data.Length - _position)
            {
                throw new EndOfStreamException("Truncated marshal data");
            }
            var slice = _data[_position..(_position + count)];
            _position += count;
            return slice;
        }

        private int ReadInt32()
        {
            var raw = ReadBytes(4);
            return BinaryPrimitives.ReadInt32LittleEndian(raw);
        }

        private long ReadInt64()
        {
            var raw = ReadBytes(8);
            return BinaryPrimitives.ReadInt64LittleEndian(raw);
        }

        private uint ReadUInt32()
        {
            var raw = ReadBytes(4);
            return BinaryPrimitives.ReadUInt32LittleEndian(raw);
        }
    }
}

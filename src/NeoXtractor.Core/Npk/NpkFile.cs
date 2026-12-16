using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Core.Npk;

/// <summary>
/// Main class for handling NPK/EXPK files, ported from core/npk/npk_file.py.
/// </summary>
public sealed class NpkFile : IIndexedArchiveReader
{
    private const int HeaderSize = 24;
    private const int ShortRecordSize = 28;
    private const int LongRecordSize = 32;
    private const int RecordFieldsSize = 24;

    private static readonly Lazy<INpkExtension[]> Extensions = new(() =>
        GamePlugins.Capabilities<INpkExtension>().ToArray());

    private readonly Stream _stream;
    private readonly Lock? _streamGate;
    private readonly INpkExtension? _extension;
    private readonly Lock _statefulDecodeGate = new();
    private Arc4? _arcKey;
    private readonly Dictionary<IndexRecord, Arc4> _entryStarts = [];
    private ExpkKeyGenerator? _keyGenerator;
    private bool _hasNameTable;
    private bool _disposed;

    public NpkFileType FileType { get; private set; }

    public int FileCount { get; private set; }

    public uint Var1 { get; private set; }

    public uint EncryptMode { get; private set; }

    public uint HashMode { get; private set; }

    public long IndexOffset { get; private set; }

    public int InfoSize { get; private set; }

    public NpkReadOptions Options { get; }

    private readonly List<IndexRecord> _indices = [];
    private readonly ArchiveEntryCache _cache = new();

    private sealed class IndexRecord : ArchiveIndexRecord
    {
        public uint Crc { get; set; }
        public CompressionType ZipFlag { get; set; }
        public DecryptionType EncryptFlag { get; set; }

        protected override string Compression => ZipFlag.ToString();
        protected override string Encryption => EncryptFlag.ToString();
    }

    public IEnumerable<ArchiveEntryHandle> EnumerateEntries() => ArchiveEntryHandle.FromIndex(this);

    public ArchiveEntryInfo GetEntryInfo(int index) => _indices[index].GetInfo();

    public string FilePath { get; }

    public string ArchiveType => FileType.ToString();

    public NpkFile(string filePath, NpkReadOptions? options = null)
        : this(filePath, options, null)
    {
    }

    internal NpkFile(string filePath, NpkReadOptions? options, INpkExtension? extension)
        : this(filePath, SharedFile.OpenRead(filePath), null, options, extension)
    {
    }

    /// <summary>Owns the seekable entry stream. Siblings sharing a container must use the same read lock.</summary>
    public static NpkFile OpenEmbedded(string name, Stream stream, Lock readLock, INpkExtension extension)
    {
        if (readLock is null)
        {
            throw new ArgumentNullException(nameof(readLock));
        }

        lock (readLock)
        {
            return new NpkFile(name, stream, readLock, null, extension);
        }
    }

    private NpkFile(string filePath, Stream stream, Lock? readLock, NpkReadOptions? options, INpkExtension? extension)
    {
        FilePath = filePath;
        Options = options ?? new NpkReadOptions();

        Log.Info($"Opening NPK file: {filePath}");

        _stream = stream;
        _streamGate = readLock;
        _extension = extension;

        try
        {
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new InvalidDataException($"NPK requires a seekable source: {filePath}");
            }
            ReadHeader();
            ReadIndices();
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    private void ReadHeader()
    {
        Log.Debug($"Reading NPK header from {FilePath}");

        Span<byte> magic = stackalloc byte[4];
        _stream.ReadExactly(magic);

        if (magic.SequenceEqual("NXPK"u8))
        {
            FileType = NpkFileType.Nxpk;
        }
        else if (magic.SequenceEqual("EXPK"u8))
        {
            FileType = NpkFileType.Expk;
        }
        else
        {
            throw new InvalidDataException($"Not a valid NPK file: {FilePath}");
        }

        Log.Debug($"NPK type: {FileType}");

        var count = BinaryReaderEx.ReadUInt32(_stream);
        if (count > int.MaxValue)
        {
            throw new InvalidDataException($"NPK entry count exceeds the supported range: {count}.");
        }
        FileCount = (int)count;
        Var1 = BinaryReaderEx.ReadUInt32(_stream);
        var flags = BinaryReaderEx.ReadUInt32(_stream);
        EncryptMode = flags & 0xFF;
        _hasNameTable = (flags & 0x100) != 0;
        HashMode = BinaryReaderEx.ReadUInt32(_stream);
        var offsetLow = BinaryReaderEx.ReadUInt32(_stream);

        // In the v1 layout, the header stores the index position in two words.
        var offset = ((ulong)Var1 << 32) | offsetLow;
        if (Var1 == 1 && _stream.Length < (1L << 32))
        {
            // Retain the old EOF-relative lookup for small NeoX 2.0 packages.
            InfoSize = Options.InfoSize ?? (_hasNameTable || HashMode == 2 ? ShortRecordSize : LongRecordSize);
            IndexOffset = _stream.Length - (long)FileCount * InfoSize;
        }
        else
        {
            if (offset > (ulong)_stream.Length || (FileCount > 0 && offset < HeaderSize))
            {
                throw new InvalidDataException($"NPK index offset 0x{offset:X} is outside the file.");
            }
            IndexOffset = (long)offset;
            InfoSize = Options.InfoSize ?? DetermineInfoSize();
        }

        var indexLength = (long)FileCount * InfoSize;
        if (FileCount > 0 && (InfoSize is not (ShortRecordSize or LongRecordSize)
            || IndexOffset < HeaderSize || indexLength > _stream.Length - IndexOffset
            || indexLength > Array.MaxLength))
        {
            throw new InvalidDataException(
                $"Invalid NPK index range: {FileCount} records of {InfoSize} bytes at 0x{IndexOffset:X}.");
        }

        Log.Info($"NPK entry count: {FileCount}");
        Log.Info($"NPK header word at 0x08: {Var1}");
        Log.Info($"NPK encryption mode: {EncryptMode}");
        Log.Info($"NPK hash mode: {HashMode}");
        Log.Info($"NPK index offset: 0x{IndexOffset:X}");

        Log.Debug($"NPK index entry size: {InfoSize}");
    }

    private int DetermineInfoSize()
    {
        if (_hasNameTable || HashMode == 2)
        {
            return ShortRecordSize;
        }
        if (FileCount == 0)
        {
            return 0;
        }

        var size = (_stream.Length - IndexOffset) / FileCount;
        if (size is not (ShortRecordSize or LongRecordSize))
        {
            throw new InvalidDataException($"Unsupported NPK index record size: {size} bytes.");
        }
        return (int)size;
    }

    private string[] ReadEntryNames(long offset)
    {
        if (!_hasNameTable && HashMode != 2)
        {
            return [];
        }

        _stream.Position = offset;
        if (!_hasNameTable)
        {
            return ReadLegacyNames();
        }

        // NXFN contains either raw names or a zlib stream, both with declared lengths.
        Span<byte> header = stackalloc byte[16];
        if (_stream.Length - offset < header.Length)
        {
            return [];
        }
        _stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("NXFN"u8))
        {
            return ReadLegacyNames();
        }

        var compression = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        var storedLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var decodedLength = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        if (header[4] != 0 || compression > 1
            || storedLength > _stream.Length - _stream.Position
            || storedLength > Array.MaxLength || decodedLength > Array.MaxLength
            || (compression == 0 && storedLength != decodedLength))
        {
            return [];
        }

        var stored = new byte[storedLength];
        _stream.ReadExactly(stored);
        if (compression == 0)
        {
            return SplitNames(stored, keepEmpty: true);
        }

        try
        {
            using var input = new MemoryStream(stored);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var decoded = new MemoryStream();
            Span<byte> buffer = stackalloc byte[4096];
            var remaining = (int)decodedLength;
            while (remaining > 0)
            {
                var chunk = buffer[..Math.Min(remaining, buffer.Length)];
                zlib.ReadExactly(chunk);
                decoded.Write(chunk);
                remaining -= chunk.Length;
            }
            return zlib.ReadByte() == -1
                ? SplitNames(decoded.GetBuffer().AsSpan(0, (int)decoded.Length), keepEmpty: true)
                : [];
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            Log.Warning($"Could not decode NPK name table: {exception.Message}");
            return [];
        }
    }

    private string[] ReadLegacyNames()
    {
        var remaining = _stream.Length - _stream.Position;
        if (remaining > Array.MaxLength)
        {
            throw new InvalidDataException("NPK name table exceeds the supported size.");
        }

        var data = new byte[(int)remaining];
        _stream.ReadExactly(data);
        return SplitNames(data);
    }

    private static string[] SplitNames(ReadOnlySpan<byte> data, bool keepEmpty = false)
    {
        var names = new List<string>();
        foreach (var range in data.Split((byte)0))
        {
            var name = data[range];
            if (keepEmpty || !name.IsEmpty)
            {
                names.Add(Encoding.UTF8.GetString(name));
            }
        }
        return names.ToArray();
    }

    private void ReadIndices()
    {
        if (FileCount == 0)
        {
            return;
        }

        var indexData = new byte[FileCount * InfoSize];
        _stream.Position = IndexOffset;
        _stream.ReadExactly(indexData);
        var companionNames = _streamGate is null && FileType == NpkFileType.Nxpk
            ? NpkNameSidecar.Read(FilePath, indexData, FileCount)
            : [];
        if (FileType == NpkFileType.Expk)
        {
            _keyGenerator = new ExpkKeyGenerator();
            indexData = _keyGenerator.Decrypt(indexData);
        }
        if (HashMode == 3)
        {
            _arcKey = new Arc4("61ea476e-8201-11e5-864b-fcaa147137b7");
            indexData = _arcKey.Decrypt(indexData);
        }
        var indexExtension = DecryptGameIndex(ref indexData);

        var names = ReadEntryNames(IndexOffset + indexData.Length);
        for (var i = 0; i < FileCount; i++)
        {
            var record = indexData.AsSpan(i * InfoSize, InfoSize);
            var fields = record[^RecordFieldsSize..];
            // The flags are separate bytes. The last byte extends the payload offset.
            var zipFlag = fields[20] == 5 ? CompressionType.Lz4 : fields[20];
            var encryptFlag = fields[22] == 3 ? DecryptionType.AdvancedXor : fields[22];
            var index = new IndexRecord
            {
                FileSignature = ReadFileSignature(record),
                FileOffset = ReadFileOffset(fields),
                FileLength = BinaryPrimitives.ReadUInt32LittleEndian(fields[4..]),
                FileOriginalLength = BinaryPrimitives.ReadUInt32LittleEndian(fields[8..]),
                Crc = BinaryPrimitives.ReadUInt32LittleEndian(fields[16..]),
                ZipFlag = new CompressionType(zipFlag),
                EncryptFlag = new DecryptionType(encryptFlag),
            };
            var archiveName = i < names.Length && !string.IsNullOrEmpty(names[i]) ? names[i] : null;
            var companionName = i < companionNames.Length ? companionNames[i] : null;
            var signatureKey = $"0x{index.FileSignature:x}";
            index.Filename = archiveName ?? companionName ?? Options.IndexedEntryPaths?.GetValueOrDefault(signatureKey)
                ?? _extension?.FindEntryPath(index.FileSignature)
                ?? indexExtension?.FindEntryPath(index.FileSignature) ?? signatureKey;

            Log.Debug($"Index {i}: {index.GetInfo()}");
            _indices.Add(index);
        }
    }

    private INpkExtension? DecryptGameIndex(ref byte[] indexData)
    {
        if (EncryptMode == 0)
        {
            return null;
        }

        foreach (var extension in Extensions.Value)
        {
            if (extension.TryDecryptIndex(EncryptMode, indexData, IsValidIndex) is { } decrypted)
            {
                indexData = decrypted;
                return extension;
            }
        }
        if (IsValidIndex(indexData))
        {
            return null;
        }
        throw new InvalidDataException($"No installed plugin could decrypt the NPK index (mode {EncryptMode}).");
    }

    private bool IsValidIndex(byte[] data)
    {
        if (data.LongLength != (long)FileCount * InfoSize)
        {
            return false;
        }
        ulong previousSignature = 0;
        for (var i = 0; i < FileCount; i++)
        {
            var record = data.AsSpan(i * InfoSize, InfoSize);
            var fields = record[^RecordFieldsSize..];
            var signature = ReadFileSignature(record);
            var offset = ReadFileOffset(fields);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(fields[4..]);
            if (signature < previousSignature || offset > IndexOffset || length > IndexOffset - offset)
            {
                return false;
            }
            previousSignature = signature;
        }
        return true;
    }

    private static ulong ReadFileSignature(ReadOnlySpan<byte> record) => record.Length == LongRecordSize
        ? BinaryPrimitives.ReadUInt64LittleEndian(record)
        : BinaryPrimitives.ReadUInt32LittleEndian(record);

    private static long ReadFileOffset(ReadOnlySpan<byte> fields) =>
        ((long)fields[23] << 32) | BinaryPrimitives.ReadUInt32LittleEndian(fields);

    public bool IsEntryLoaded(int index) => _cache.Find(index) is not null;

    public bool HasEntryData(int index) => _cache.Find(index) is { DataReleased: false };

    public void ReleaseEntryData(int index) => _cache.Release(index);

    public ArchiveEntry? FindEntryByName(string path) => _cache.FindByName(path);

    public ArchiveEntry? FindEntryById(int index)
    {
        if (index < 0 || index >= _indices.Count)
        {
            var failed = new ArchiveEntry();
            Log.Critical($"Entry index out of range: {index}");
            failed.DataFlags |= ArchiveEntryDataFlags.Error;
            return failed;
        }
        return _cache.Find(index);
    }

    /// <summary>
    /// Hash mode 3 decrypts payloads with a single ARC4 keystream that advances
    /// per entry, so those archives must be decoded in index order.
    /// </summary>
    public bool CanDecodeConcurrently => HashMode != 3;
    public bool CanReloadEntries => true;

    /// <summary>
    /// Loads an entry into the entry cache using the archive's own stream.
    /// </summary>
    public ArchiveEntry LoadEntry(int index)
    {
        var entry = DecodeEntry(index);
        PublishEntry(index, entry);
        return entry;
    }

    /// <summary>
    /// Loads an entry into the entry cache (load_entry).
    /// </summary>
    public ArchiveEntry LoadEntry(int index, Stream stream)
    {
        var entry = DecodeEntry(index, (offset, buffer) =>
        {
            stream.Seek(offset, SeekOrigin.Begin);
            stream.ReadExactly(buffer);
        });
        PublishEntry(index, entry);
        return entry;
    }

    /// <summary>
    /// Decodes an entry from the archive stream without caching it.
    /// </summary>
    public ArchiveEntry DecodeEntry(int index) => DecodeEntry(index, ReadPayloadAt);

    /// <summary>Publishes a decoded entry into the entry cache.</summary>
    public void PublishEntry(int index, ArchiveEntry entry) => _cache.Publish(index, entry);

    private ArchiveEntry DecodeEntry(int index, Action<long, byte[]> readPayload)
    {
        if (CanDecodeConcurrently)
        {
            return DecodeEntryCore(index, readPayload);
        }

        lock (_statefulDecodeGate)
        {
            return DecodeEntryCore(index, readPayload);
        }
    }

    private ArchiveEntry DecodeEntryCore(int index, Action<long, byte[]> readPayload)
    {
        var record = _indices[index];
        var entry = new ArchiveEntry(record);
        LoadEntryData(entry, record, readPayload);

        // Update filename with extension.
        // For NXFN-backed names, keep an existing extension, otherwise append the detected one.
        var existingExt = Path.GetExtension(entry.Filename);
        if (existingExt.Length == 0 && !string.IsNullOrEmpty(entry.Extension))
        {
            entry.Filename = $"{entry.Filename}.{entry.Extension}";
        }

        entry.State = ArchiveEntryState.Cached;
        return entry;
    }

    private void ReadPayloadAt(long offset, byte[] buffer)
    {
        if (_streamGate is not null)
        {
            lock (_streamGate)
            {
                _stream.Position = offset;
                _stream.ReadExactly(buffer);
            }
            return;
        }

        var handle = ((FileStream)_stream).SafeFileHandle;
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(handle, buffer.AsSpan(total), offset + total);
            if (read <= 0)
            {
                throw new EndOfStreamException(
                    $"{FilePath}: unexpected end of data at 0x{offset + total:X} while reading an entry");
            }

            total += read;
        }
    }

    private static byte[] DecompressEntry(byte[] data, CompressionType compression, uint originalLength) =>
        compression.Value switch
        {
            CompressionType.Zlib => Decompression.ZlibDecompress(data, originalLength),
            CompressionType.Lz4 => Decompression.Lz4Decompress(data, originalLength),
            CompressionType.Zstandard => Decompression.ZstdDecompress(data),
            _ => data,
        };

    private void LoadEntryData(ArchiveEntry entry, IndexRecord record, Action<long, byte[]> readPayload)
    {
        if (entry.FileOffset > _stream.Length || entry.FileLength > _stream.Length - entry.FileOffset)
        {
            throw new InvalidDataException(
                $"NPK entry {entry.Filename} exceeds the file range at 0x{entry.FileOffset:X}.");
        }
        if (entry.FileLength > Array.MaxLength)
        {
            throw new InvalidDataException($"NPK entry {entry.Filename} exceeds the supported payload size.");
        }

        entry.Data = new byte[entry.FileLength];
        readPayload(entry.FileOffset, entry.Data);

        if (FileType == NpkFileType.Expk && _keyGenerator is not null)
        {
            entry.Data = _keyGenerator.Decrypt(entry.Data);
        }

        if (record.EncryptFlag.Value != DecryptionType.None)
        {
            var key = Options.DecryptionKey;
            if (record.EncryptFlag.Value == DecryptionType.BasicXor && key is null)
            {
                entry.DataFlags |= ArchiveEntryDataFlags.Encrypted;
            }

            entry.Data = Decryption.DecryptEntry(entry.Data, record.EncryptFlag,
                record.FileLength, record.FileOriginalLength, record.Crc, key);
        }

        // entry.zip_flag == CompressionType.NONE and self.hash_mode == 3:
        // Special case: ARC4-LZ4 compression
        var triedAndFailed = HashMode != 3;

        if (HashMode == 3 && !triedAndFailed && _arcKey is not null)
        {
            try
            {
                if (record.ZipFlag.Value == CompressionType.None)
                {
                    entry.Data = GetEntryStream(record, _arcKey).Decrypt(entry.Data);
                }
                else if (record.ZipFlag.Value == CompressionType.Lz4)
                {
                    entry.Data = DecompressEntry(entry.Data, record.ZipFlag, record.FileOriginalLength);
                }
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                triedAndFailed = true;
            }
        }

        if (record.ZipFlag.Value != CompressionType.None && triedAndFailed)
        {
            try
            {
                entry.Data = DecompressEntry(entry.Data, record.ZipFlag, record.FileOriginalLength);
            }
            catch
            {
                if (record.EncryptFlag.Value == DecryptionType.BasicXor)
                {
                    Log.Error("Error decompressing the file, did you choose the correct key for this NPK?");
                    entry.DataFlags |= ArchiveEntryDataFlags.Encrypted;
                }
                else
                {
                    Log.Critical($"Error decompressing the file using {record.ZipFlag} compression, open a GitHub issue");
                    entry.DataFlags |= ArchiveEntryDataFlags.Error;
                }
                return;
            }
        }

        NpkPayloadProcessing.Process(entry, entry.Filename, UnwrapGamePayload);
    }

    // Under _statefulDecodeGate, only each row's first ordered read advances the
    // shared stream. Replaying a released row uses a private copy of its start.
    private Arc4 GetEntryStream(IndexRecord record, Arc4 stream)
    {
        if (_entryStarts.TryGetValue(record, out var start))
        {
            return start.Copy();
        }
        _entryStarts.Add(record, stream.Copy());
        return stream;
    }

    private NpkPayloadLayer? UnwrapGamePayload(ArchiveEntry entry, string entryPath)
    {
        var configuredPath = Options.EntryPaths?.GetValueOrDefault($"0x{entry.FileSignature:x}");
        if (_extension?.UnwrapPayload(entry.FileSignature, entryPath, entry.Data, configuredPath) is { } local)
        {
            return local;
        }

        foreach (var extension in Extensions.Value)
        {
            if (extension.UnwrapPayload(entry.FileSignature, entryPath, entry.Data, configuredPath) is { } layer)
            {
                return layer;
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _entryStarts.Clear();
            _cache.Clear();
            _stream.Dispose();
            _disposed = true;
        }
    }
}

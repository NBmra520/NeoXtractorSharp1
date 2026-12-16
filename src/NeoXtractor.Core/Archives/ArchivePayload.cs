namespace NeoXtractor.Core.Archives;

/// <summary>
/// A snapshot of the two byte buffers. A default snapshot means released, while
/// an empty array is a loaded, zero-length resource. Readers own the arrays.
/// </summary>
public readonly struct ArchivePayload
{
    private readonly byte[]? _data;

    internal ArchivePayload(byte[] data, byte[]? source = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        _data = data;
        Source = source;
    }

    public byte[] Data => _data ?? [];
    public byte[]? Source { get; }
    public bool IsReleased => _data is null;

    public long RetainedBytes => Data.LongLength +
        (ReferenceEquals(_data, Source) ? 0 : Source?.LongLength ?? 0);

    public byte[] ForExport(bool decoded) => decoded ? Data : Source ?? Data;
}

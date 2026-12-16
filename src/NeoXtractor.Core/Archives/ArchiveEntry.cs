namespace NeoXtractor.Core.Archives;

/// <summary>Materialized archive entry and its exportable payloads.</summary>
public sealed class ArchiveEntry
{
    private string? _extension;
    private ArchivePayload _payload = new([]);
    private List<string>? _layers;
    private Dictionary<string, object?>? _metadata;

    public ArchiveEntry()
    {
    }

    internal ArchiveEntry(ArchiveIndexRecord index)
    {
        Filename = index.Filename;
        FileSignature = index.FileSignature;
        FileOffset = index.FileOffset;
        FileLength = index.FileLength;
        FileOriginalLength = index.FileOriginalLength;
        IndexHash = index.IndexHash;
    }

    public string Filename { get; set; } = string.Empty;
    public ulong FileSignature { get; set; }
    public long FileOffset { get; set; }
    public uint FileLength { get; set; }
    public uint FileOriginalLength { get; set; }
    public string IndexHash { get; set; } = string.Empty;

    public ArchivePayload Payload => _payload;

    public byte[] Data
    {
        get => _payload.Data;
        set => _payload = new ArchivePayload(value, _payload.Source);
    }

    /// <summary>Entry bytes were synthesized in memory (bank media) and cannot be reloaded.</summary>
    public bool IsSynthetic { get; set; }

    /// <summary>
    /// The payload was discarded to keep large archives out of memory; calling
    /// <c>LoadEntry</c> again restores it from the package.
    /// </summary>
    public bool DataReleased => _payload.IsReleased;

    /// <summary>Release only after consumers finish with this instance.</summary>
    public void ReleaseData()
    {
        if (!IsSynthetic)
        {
            _payload = default;
        }
    }

    /// <summary>Detach cache metadata without invalidating a viewer still holding this entry.</summary>
    public ArchiveEntry WithoutPayload()
    {
        if (IsSynthetic || DataReleased)
        {
            return this;
        }

        var copy = (ArchiveEntry)MemberwiseClone();
        copy._payload = default;
        copy._layers = _layers is null ? null : [.. _layers];
        copy._metadata = _metadata is null ? null : new(_metadata);
        return copy;
    }

    public ArchiveEntryDataFlags DataFlags { get; set; } = ArchiveEntryDataFlags.None;

    public ArchiveEntryState State { get; set; } = ArchiveEntryState.Unloaded;

    /// <summary>Wrappers removed during payload decoding.</summary>
    public List<string> UnwrapLayers => _layers ??= [];

    /// <summary>Original source bytes when a format processor produced a decoded view.</summary>
    public byte[]? SourceData
    {
        get => _payload.Source;
        set
        {
            if (!DataReleased || value is not null)
            {
                _payload = new ArchivePayload(Data, value);
            }
        }
    }

    public string SourceExtension { get; set; } = string.Empty;

    public string? ProcessedBy { get; set; }

    public bool HasDecodedView { get; set; }

    public Dictionary<string, object?> FormatMetadata => _metadata ??= [];

    /// <summary>Category determined by the file extension (WPK loader stores it here).</summary>
    public string Category { get; set; } = ArchiveEntryCategories.Other;

    /// <summary>The payload came from a loose file adjacent to the archive.</summary>
    public bool IsLooseFile { get; set; }

    public string Name => Filename;

    public string Basename => Path.GetFileName(Name);

    public string Extension
    {
        get => _extension ?? Path.GetExtension(Name).TrimStart('.');
        set => _extension = value;
    }

    internal void ResetLayers() => _layers?.Clear();

    public string? GetLoadError()
    {
        if (_metadata?.GetValueOrDefault("load_error")?.ToString() is { Length: > 0 } message)
        {
            return message;
        }

        return DataFlags.HasFlag(ArchiveEntryDataFlags.Error) ? "Could not decode the archive entry." : null;
    }

    public byte[] GetExportData(bool decoded = true) => _payload.ForExport(decoded || !HasDecodedView);

    public string GetExportFilename(bool decoded = true) =>
        ArchiveExportPath.SelectFilename(Filename, HasDecodedView, _extension, SourceExtension, decoded);

    public void SaveToFile(string path, bool decoded = true)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        File.WriteAllBytes(path, GetExportData(decoded));
    }

    public override string ToString() =>
        $"ArchiveEntry(filename='{Filename}', length={FileLength})";
}

using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Gui.Workers;

internal sealed record WorkerRequest(Guid Id, string Operation, JsonElement Arguments);
internal sealed record WorkerReply(Guid Id, JsonElement Value, string? Error = null, bool Progress = false);
internal sealed record OpenRequest(string Path, GameConfig? Config, IReadOnlyDictionary<string, string>? EntryPaths);
internal sealed record ArchiveHeader(string Path, string? SourceFolder, string Type, int Count, long Version,
    bool Concurrent, bool Reloadable, bool Mapped, string? IndexPath, string? GameId, bool Dependencies);
internal sealed record IndexPage(int Start, int Count);
internal sealed record ScanRequest(int[] Indices, bool ReturnMetadata = true);
internal sealed record ReplayRequest(string Operation, JsonElement Arguments);
internal sealed record ExportRecipe(JsonElement Open, ReplayRequest[] Replay, ExportRequest Request);
internal sealed record QueueJobRequest(Guid Id, string Archive, string Title, ExportRecipe Recipe);
internal sealed record ExportTaskItem(Guid Id, string Archive, string Destination, string Title, int Total,
    int Completed = 0, string Status = "Queued", string[]? Errors = null, int? WorkerProcessId = null)
{
    [JsonIgnore]
    public bool IsActive => Status is "Queued" or "Running" or "Cancelling";
    [JsonIgnore]
    public string Summary => $"{Path.GetFileName(Archive)} · {Title} · {Completed:N0}/{Total:N0} · {Status}";
    [JsonIgnore]
    public IReadOnlyList<string> Failures => Errors ?? [];
}
internal sealed record ScanRow(int Index, ArchiveEntryInfo Info, EntryDescription? Entry, bool BipedHead, string? Label = null);
internal sealed record WwiseAction(string Action, string? Path = null, string[]? Paths = null, string? Output = null, bool Dedupe = true);
internal sealed record MappingRequest(string[]? Tables, string? IndexPath);
internal sealed record WwiseRequest(string Path, bool Dedupe);
internal sealed record ExportSelection(int Index, string DisplayName, string? Filename, string? FallbackName, ArchiveEntryInfo? Expected = null);
internal sealed record ExportRequest(long Version, string Destination, ArchiveExportOptions Options, ExportSelection[] Items);
internal sealed record EntryDescription(string Filename, ulong Signature, long Offset, uint Length, uint OriginalLength,
    string IndexHash, string Extension, string SourceExtension, string Category, ArchiveEntryDataFlags Flags,
    ArchiveEntryState State, bool Synthetic, bool Loose, bool DecodedView, string? ProcessedBy,
    string[] Layers, Dictionary<string, JsonElement> Metadata)
{
    public static EntryDescription FromEntry(ArchiveEntry entry) => new(entry.Filename, entry.FileSignature,
        entry.FileOffset, entry.FileLength, entry.FileOriginalLength, entry.IndexHash, entry.Extension,
        entry.SourceExtension, entry.Category, entry.DataFlags, entry.State, entry.IsSynthetic,
        entry.IsLooseFile, entry.HasDecodedView, entry.ProcessedBy, [.. entry.UnwrapLayers],
        entry.FormatMetadata.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)));

    public ArchiveEntry Materialize(byte[]? data = null, byte[]? source = null, bool retainSynthetic = true)
    {
        var entry = new ArchiveEntry
        {
            Filename = Filename, FileSignature = Signature, FileOffset = Offset, FileLength = Length,
            FileOriginalLength = OriginalLength, IndexHash = IndexHash, Extension = Extension,
            SourceExtension = SourceExtension, Category = Category, DataFlags = Flags, State = State,
            IsLooseFile = Loose, HasDecodedView = DecodedView, ProcessedBy = ProcessedBy
        };
        entry.UnwrapLayers.AddRange(Layers);
        foreach (var (key, value) in Metadata)
        {
            entry.FormatMetadata[key] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number when value.TryGetUInt32(out var number) => number,
                JsonValueKind.Number when value.TryGetInt64(out var number) => number,
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => value.Clone()
            };
        }
        if (data is null)
        {
            entry.ReleaseData();
        }
        else
        {
            entry.Data = data;
            entry.SourceData = source;
        }
        entry.IsSynthetic = retainSynthetic && Synthetic;
        return entry;
    }
}

internal static class WorkerWire
{
    public static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value);
    public static T Get<T>(JsonElement value) => value.Deserialize<T>()!;

    public static void Write<T>(Stream pipe, T value) => WriteBytes(pipe, JsonSerializer.SerializeToUtf8Bytes(value));
    public static T Read<T>(Stream pipe) => JsonSerializer.Deserialize<T>(ReadBytes(pipe)
        ?? throw new InvalidDataException("Missing worker message."))!;

    public static void WriteBytes(Stream pipe, byte[]? data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, data?.Length ?? -1);
        pipe.Write(length);
        if (data is not null) pipe.Write(data);
    }

    public static byte[]? ReadBytes(Stream pipe)
    {
        Span<byte> length = stackalloc byte[4];
        pipe.ReadExactly(length);
        var count = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (count == -1) return null;
        if (count < 0 || count > Array.MaxLength) throw new InvalidDataException("Invalid worker message length.");
        var data = GC.AllocateUninitializedArray<byte>(count);
        pipe.ReadExactly(data);
        return data;
    }
}

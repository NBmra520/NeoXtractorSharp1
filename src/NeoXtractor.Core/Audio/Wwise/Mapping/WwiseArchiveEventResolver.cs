using System.Buffers.Binary;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Hashing;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Audio.Wwise.Mapping;

public sealed class WwiseArchiveEventResolver
{
    private readonly IArchiveReader _archive;
    private readonly BankDatabase _database = new();
    private readonly WwiseEventIndex _names = new();
    private readonly Dictionary<uint, HashSet<int>> _inline = [];
    private readonly WwisePreviewPlaylist _playlist = new();
    public int BankCount { get; private set; }
    public IReadOnlyList<string> EventNames { get; private set; } = [];

    private WwiseArchiveEventResolver(IArchiveReader archive) => _archive = archive;

    public static WwiseArchiveEventResolver Build(IArchiveReader archive, string? eventIndexPath,
        CancellationToken token)
    {
        if (!archive.CanReloadEntries) throw new NotSupportedException("Wwise event lookup requires random archive access.");
        var result = new WwiseArchiveEventResolver(archive);
        if (eventIndexPath is not null) result._names.LoadHashIndex(eventIndexPath);
        var scanner = archive as IArchiveEntryScanner;
        for (var row = 0; row < archive.FileCount; row++)
        {
            token.ThrowIfCancellationRequested();
            var handle = archive.GetEntryHandle(row);
            var extension = Path.GetExtension(handle.Info.Filename);
            if (extension.Length > 0 && !extension.Equals(".bnk", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var entry = scanner?.ScanEntry(row) ?? handle.Decode();
                if (entry.GetLoadError() is not null || entry.DataReleased ||
                    !entry.Data.AsSpan().StartsWith("BKHD"u8)) continue;
                result._database.AddBankBytes(entry.Data);
                result.BankCount++;
                foreach (var id in BnkContainer.MediaIds(entry.Data))
                {
                    if (!result._inline.TryGetValue(id, out var owners)) result._inline[id] = owners = [];
                    owners.Add(row);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or OverflowException)
            {
                Log.Warning($"Skipping unreadable Wwise bank at row {row}: {ex.Message}");
            }
        }
        result.EventNames = result._names.NameByHash
            .Where(pair => result._database.Objects.TryGetValue(pair.Key, out var obj) && obj.HircType == BankDatabase.HircEvent)
            .Select(pair => pair.Value).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Log.Info($"Wwise event preview: {result.BankCount} banks, {result.EventNames.Count} named events, {result._database.Objects.Count} HIRC objects, {result._inline.Count} inline media IDs.");
        return result;
    }

    public bool CanPreview(string eventName, CancellationToken token, AudioEventSwitch? selection = null) =>
        Resolve(eventName, token, selection, probe: true) is not null;

    public ArchiveEntry? Resolve(string eventName, CancellationToken token, AudioEventSwitch? selection = null) =>
        Resolve(eventName, token, selection, probe: false);

    private ArchiveEntry? Resolve(string eventName, CancellationToken token, AudioEventSwitch? selection, bool probe)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(eventName)) return null;
        var id = Fnv.Hash1(eventName);
        if (_names.NameByHash.TryGetValue(id, out var known) &&
            !string.Equals(known, eventName, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!_database.Objects.TryGetValue(id, out var evt) || evt.HircType != BankDatabase.HircEvent)
            return null;
        var hasCandidate = false;
        foreach (var sid in _playlist.Candidates(_database, id, probe, selection))
        {
            token.ThrowIfCancellationRequested();
            hasCandidate = true;
            if (ReadMedia(sid, token) is { } media) return media;
        }
        if (!hasCandidate && !probe)
            throw new NotSupportedException("No supported Wwise Play action or standalone sound branch.");
        return null;
    }

    private ArchiveEntry? ReadMedia(uint sid, CancellationToken token)
    {
        // A bank can embed only the prefetch portion of a streamed WEM.
        // Prefer complete external media when the inline payload is incomplete.
        byte[]? complete = null;
        var conflicting = false;
        if (_inline.TryGetValue(sid, out var owners))
        {
            foreach (var owner in owners)
            {
                token.ThrowIfCancellationRequested();
                var bank = _archive.GetEntryHandle(owner).Decode();
                if (bank.GetLoadError() is not null || bank.DataReleased) continue;
                var media = BnkContainer.ReadMedia(bank.Data, sid);
                if (media is null || !IsCompleteMedia(media)) continue;
                if (complete is null) complete = media;
                else if (!complete.AsSpan().SequenceEqual(media)) conflicting = true;
            }
            if (complete is not null && !conflicting) return MediaEntry(sid, complete);
        }
        var row = _archive.FindEntryByPathHash($"{sid}.wem");
        if (row >= 0)
        {
            var entry = _archive.GetEntryHandle(row).Decode();
            if (entry.GetLoadError() is null && !entry.DataReleased && IsCompleteMedia(entry.Data))
                return MediaEntry(sid, entry.Data);
        }
        if (conflicting) throw new NotSupportedException("The Wwise media ID has conflicting payloads in multiple banks.");
        return null;
    }

    private static ArchiveEntry MediaEntry(uint id, byte[] data) =>
        new() { Filename = $"{id}.wem", Extension = "wem", Data = data };

    private static bool IsCompleteMedia(byte[] data)
    {
        if (data.Length < 12 || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return false;
        var size = data.AsSpan().StartsWith("RIFF"u8) ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4)) :
            data.AsSpan().StartsWith("RIFX"u8) ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4)) : 0;
        return size >= 4 && (long)size + 8 <= data.Length;
    }
}

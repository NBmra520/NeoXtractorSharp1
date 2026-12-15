using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio.Wwise;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Formats;

namespace NeoXtractor.Core.Audio.Wwise.Mapping;

/// <summary>
/// Turn banks stored inside a package into playable media entries
/// (id5mapping/wwise/bnk_media.py).
///
/// The package stores event banks (.bnk) whose embedded media are not directly
/// playable entries. This module expands every bank media into a synthetic
/// ".wem" entry, then labels those entries with the event names mounted in the
/// <see cref="WwiseEventIndex"/>.
/// </summary>
public static class BnkMedia
{
    private const string WwiseSidKey = "wwise_sid";

    private readonly record struct StreamKey(uint Total, ulong Lo, ulong Hi);

    private readonly record struct Digest(ulong Lo, ulong Hi);

    /// <summary>Wwise media shortID of a bank-media entry, if it was expanded from a bank.</summary>
    public static uint? GetWwiseSid(ArchiveEntry entry) =>
        entry.FormatMetadata.TryGetValue(WwiseSidKey, out var value) && value is not null
            ? Convert.ToUInt32(value)
            : null;

    private static bool HasWwiseSid(ArchiveEntry entry) => GetWwiseSid(entry) is > 0;

    /// <summary>Wwise media shortID -&gt; package entry data (bank_scan re-export).</summary>
    public static List<(uint ShortId, byte[] Wem)> ExtractWemMedia(byte[] bankData) =>
        BnkContainer.ExtractWemMedia(bankData);

    /// <summary>
    /// Display name for a bank media entry: event name when known, otherwise the
    /// generic Wwise shortID name.
    /// </summary>
    public static string WemDisplayName(uint sid, WwiseEventIndex? wwiseIndex = null)
    {
        var label = wwiseIndex?.LabelForSid(sid);
        return string.IsNullOrEmpty(label) ? $"{sid}.wem" : $"{label}.wem";
    }


    /// <summary>Replace every bank entry by one entry per embedded media.</summary>
    public static int ExpandBanks(IArchiveIndexEditor archive, WwiseEventIndex? wwiseIndex = null, bool dedupeMedia = true)
    {
        var fileCount = archive.FileCount;
        if (fileCount == 0)
        {
            return 0;
        }

        var plans = new Dictionary<int, List<(uint Sid, byte[] Payload)>>();
        var seenMedia = new HashSet<(int? StreamRow, uint Sid, Digest Content)>();
        Dictionary<StreamKey, int>? streamIndex = null;
        var usedRows = new HashSet<int>();
        var droppedRows = new HashSet<int>();
        var expandedBanks = 0;
        long droppedBanks = 0;

        for (var oldRow = 0; oldRow < fileCount; oldRow++)
        {
            if (archive.FindEntryById(oldRow) is not { } entry)
            {
                continue;
            }
            if (!string.Equals(entry.Extension, "bnk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (entry.Data.Length == 0 && entry.FileLength > 0)
            {
                try
                {
                    entry = archive.LoadEntry(oldRow);
                }
                catch (Exception)
                {
                    droppedBanks++;
                    droppedRows.Add(oldRow);
                    continue;
                }
            }
            List<(uint ShortId, byte[] Wem)> media;
            try
            {
                media = ExtractWemMedia(entry.Data);
            }
            catch (Exception)
            {
                droppedBanks++;
                droppedRows.Add(oldRow);
                continue;
            }
            finally
            {
                // ExtractWemMedia slices out copies, so the bank payload can be
                // released immediately instead of keeping every bank resident
                // until the whole expansion finishes.
                archive.ReleaseEntryData(oldRow);
            }

            var plan = new List<(uint Sid, byte[] Payload)>();
            foreach (var (sid, payload) in media)
            {
                if (payload.Length == 0)
                {
                    continue;
                }
                if (dedupeMedia)
                {
                    var stream = StreamCopy(archive, payload, ref streamIndex);
                    var digest = ContentDigest(payload);
                    var identity = stream is { } match ? (match.Row, 0u, digest) : ((int?)null, sid, digest);
                    if (!seenMedia.Add(identity))
                    {
                        continue;
                    }
                    if (stream is { } existing)
                    {
                        usedRows.Add(existing.Row);
                        plan.Add((sid, existing.Data));
                        expandedBanks++;
                        continue;
                    }
                }
                plan.Add((sid, payload));
                expandedBanks++;
            }
            plans[oldRow] = plan;
        }

        if (expandedBanks == 0 && droppedBanks == 0)
        {
            return 0;
        }

        // Two media sharing one stream inside a bank means one of the two bank
        // entries is only a header describing the shared data. Only the first is
        // kept as a media entry, the others are pure duplicates.
        var claimedDigests = new HashSet<Digest>();
        var newRows = new List<ArchiveIndexItem>(fileCount);
        int added = 0, dedupedStreams = 0, dropped = 0;
        for (var oldRow = 0; oldRow < fileCount; oldRow++)
        {
            if (plans.TryGetValue(oldRow, out var plan))
            {
                foreach (var (sid, payload) in plan)
                {
                    var wem = MakeWemEntry(sid, payload, wwiseIndex);
                    newRows.Add(new ArchiveIndexItem(null, wem));
                    added++;
                }
                continue;
            }
            if (usedRows.Contains(oldRow) && dedupeMedia)
            {
                dedupedStreams++;
                continue;
            }
            if (droppedRows.Contains(oldRow))
            {
                continue;
            }
            if (archive.FindEntryById(oldRow) is not { } entry)
            {
                newRows.Add(new ArchiveIndexItem(oldRow, null));
                continue;
            }
            // Payloads of real package entries may have been released after the
            // initial scan; reload the single entry that is examined here.
            var reloaded = entry.DataReleased;
            if (reloaded)
            {
                entry = archive.LoadEntry(oldRow);
            }
            if (IsTruncatedRiff(entry.Data))
            {
                dedupedStreams++;
                if (reloaded)
                {
                    archive.ReleaseEntryData(oldRow);
                }
                continue;
            }
            if (dedupeMedia && !HasWwiseSid(entry)
                && string.Equals(entry.Extension, "wem", StringComparison.OrdinalIgnoreCase))
            {
                // The same audio can be stored twice (external .wem and inline
                // bank media); keep the first entry only.
                var digest = ContentDigest(entry.Data);
                if (!claimedDigests.Add(digest))
                {
                    dropped++;
                    if (reloaded)
                    {
                        archive.ReleaseEntryData(oldRow);
                    }
                    continue;
                }
            }
            newRows.Add(new ArchiveIndexItem(oldRow, entry));
            if (reloaded)
            {
                archive.ReleaseEntryData(oldRow);
            }
        }

        archive.ReplaceIndex(newRows);

        Log.Info($"Wwise: expanded {expandedBanks} bank media, dropped {dropped} duplicate(s), " +
                 $"{newRows.Count} entries");
        return added;
    }

    private static ArchiveEntry MakeWemEntry(uint sid, byte[] payload, WwiseEventIndex? wwiseIndex)
    {
        var entry = new ArchiveEntry
        {
            Filename = WemDisplayName(sid, wwiseIndex),
            Data = payload,
            FileSignature = sid,
            FileLength = (uint)payload.Length,
            FileOriginalLength = (uint)payload.Length,
            DataFlags = ArchiveEntryDataFlags.None,
            Category = Detection.GetFileCategory("wem"),
            State = ArchiveEntryState.Cached,
            IsSynthetic = true,
        };
        entry.Extension = "wem";
        entry.FormatMetadata[WwiseSidKey] = sid;
        return entry;
    }

    /// <summary>Find the entry that already stores this media stream inside a bank.</summary>
    private static (int Row, byte[] Data)? StreamCopy(IArchiveIndexEditor archive, byte[] payload,
        ref Dictionary<StreamKey, int>? index)
    {
        var key = StreamKeyOf(payload);
        if (key is null || !(index ??= BuildStreamMediaIndex(archive)).TryGetValue(key.Value, out var row))
        {
            return null;
        }
        try
        {
            var data = archive.FindEntryById(row) is { DataReleased: false } entry && entry.Data.Length > 0
                ? entry.Data
                : archive.DecodeEntry(row).Data;
            return data.AsSpan().SequenceEqual(payload) ? (row, data) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Dictionary<StreamKey, int> BuildStreamMediaIndex(IArchiveIndexEditor archive)
    {
        var index = new Dictionary<StreamKey, int>();
        for (var row = 0; row < archive.FileCount; row++)
        {
            if (archive.FindEntryById(row) is not { } entry)
            {
                continue;
            }

            try
            {
                var data = entry.DataReleased ? archive.DecodeEntry(row).Data : entry.Data;
                if (StreamKeyOf(data) is { } key)
                {
                    index.TryAdd(key, row);
                }
            }
            catch (Exception exception)
            {
                Log.Debug($"Could not index Wwise stream at row {row}: {exception.Message}");
            }
        }
        return index;
    }

    private static StreamKey? StreamKeyOf(byte[] payload)
    {
        if (payload.Length < 76 || !payload.AsSpan(0, 4).SequenceEqual("RIFF"u8))
        {
            return null;
        }
        var total = RiffTotal(payload);
        if (total != payload.Length)
        {
            return null;
        }
        var (lo, hi) = Hash16(payload.AsSpan(12, 64));
        return new StreamKey((uint)total, lo, hi);
    }

    private static int RiffTotal(byte[] payload)
    {
        if (payload.Length < 12 || !payload.AsSpan(0, 4).SequenceEqual("RIFF"u8))
        {
            return 0;
        }
        return 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4, 4));
    }

    /// <summary>True when a RIFF header claims more data than the entry holds.</summary>
    private static bool IsTruncatedRiff(byte[] payload)
    {
        if (payload.Length < 12 || !payload.AsSpan(0, 4).SequenceEqual("RIFF"u8))
        {
            return false;
        }
        var declared = RiffTotal(payload);
        return declared > 0 && declared > payload.Length;
    }


    /// <summary>Rename expanded media entries to their event name.</summary>
    public static int ApplyBankLabels(IArchiveIndexEditor archive, WwiseEventIndex? wwiseIndex)
    {
        if (wwiseIndex is null)
        {
            return 0;
        }
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var renamed = 0;
        for (var row = 0; row < archive.FileCount; row++)
        {
            if (archive.FindEntryById(row) is not { } entry ||
                !string.Equals(entry.Extension, "wem", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var sid = GetWwiseSid(entry);
            string? label = null;
            if (sid is not null)
            {
                label = wwiseIndex.LabelForSid(sid.Value);
            }
            else if (!string.IsNullOrEmpty(entry.IndexHash))
            {
                label = wwiseIndex.LabelForMd5(entry.IndexHash);
            }
            var name = !string.IsNullOrEmpty(label) ? $"{label}.wem" : entry.Filename;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            var candidate = name;
            var counter = 2;
            while (usedNames.Contains(candidate))
            {
                candidate = $"{stem}_{counter:00}{extension}";
                counter++;
            }
            usedNames.Add(candidate);
            if (!string.Equals(candidate, entry.Filename, StringComparison.Ordinal))
            {
                entry.Filename = candidate;
                if (entry.IsSynthetic)
                {
                    archive.RenameEntry(row, candidate);
                }
                renamed++;
            }
        }
        return renamed;
    }

    /// <summary>Mount the banks stored in the package into a fresh event index.</summary>
    public static int MountArchiveBanks(IArchiveReader archive, WwiseEventIndex wwiseIndex)
    {
        var started = Stopwatch.StartNew();
        var mounted = wwiseIndex.MountBanks(EnumerateBankData(archive));
        Log.Info($"Wwise: scanned package banks for {Path.GetFileName(archive.FilePath)} in {started.Elapsed.TotalMilliseconds:F1} ms");
        return mounted;
    }

    private static IEnumerable<byte[]> EnumerateBankData(IArchiveReader archive)
    {
        foreach (var handle in archive.EnumerateEntries())
        {
            var entry = handle.FindCached();
            if (!string.Equals(entry?.Extension ?? Path.GetExtension(handle.Info.Filename).TrimStart('.'),
                "bnk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry is null || entry.DataReleased)
            {
                try
                {
                    entry = handle.Decode();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Log.Warning($"Could not read Wwise bank {handle.Info.Filename}: {exception.Message}");
                    continue;
                }
            }

            if (entry.Data.Length > 0 && entry.GetLoadError() is null)
            {
                yield return entry.Data;
            }
        }
    }


    private static Digest ContentDigest(byte[] payload)
    {
        // Only used for equality inside one package; a truncated SHA-256 keeps
        // the same grouping as the Python tool's blake2b digest.
        var (lo, hi) = Hash16(payload);
        return new Digest(lo, hi);
    }

    private static (ulong Lo, ulong Hi) Hash16(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return (BinaryPrimitives.ReadUInt64LittleEndian(hash),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]));
    }
}

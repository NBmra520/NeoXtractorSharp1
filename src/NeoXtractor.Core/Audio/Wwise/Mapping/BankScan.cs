using System.Buffers.Binary;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Audio.Wwise.Mapping;

/// <summary>A single HIRC object: type, owning bank, and raw payload.</summary>
public sealed class HircObject
{
    public HircObject(int hircType, string bank, byte[] data)
    {
        HircType = hircType;
        Bank = bank;
        Data = data;
    }

    public int HircType { get; }
    internal uint BankVersion { get; init; }
    public string Bank { get; }
    public byte[] Data { get; }
}

/// <summary>
/// All HIRC objects of a bank folder, addressable by their 32-bit id
/// (id5mapping/wwise/bank_scan.py).
/// </summary>
public sealed class BankDatabase
{
    public const int HircEvent = 4;
    public const int HircAction = 3;
    public const int HircSound = 2;
    public const int HircMusicTrack = 11;

    public static readonly HashSet<int> HircContainers = [5, 6, 9, 10, 11, 12, 13];

    // Offsets inside an object payload, which always starts with ulID (u32).
    private const int ActionTargetOffset = 6;  // ulID + ulActionType (u16) -> idExt
    private const int SoundSourceOffset = 9;   // ulID + ulPluginID (u32) + StreamType (u8) -> sourceID

    // Music tracks (HIRC type 11), layout taken from wwiser
    // (CAkMusicTrack::SetInitialValues): ulID, u8 flags, u32 numSources, then
    // AkBankSourceData per source (u32 pluginID, u8 streamType, u32 sourceID...).
    private const int MusicTrackFirstSourceOffset = 9;
    private const int MusicTrackSourceIdOffset = 14; // 9 + pluginID (4) + streamType (1)

    private readonly Dictionary<uint, HashSet<uint>> _sourcesCache = [];

    public uint Version { get; private set; }
    public Dictionary<uint, HircObject> Objects { get; } = [];
    public HashSet<uint> MediaSids { get; } = [];

    /// <summary>Scan a .bnk file and merge its objects into the database.</summary>
    public int AddBank(string path)
    {
        var bank = Path.GetFileNameWithoutExtension(path);
        return AddBankBytes(File.ReadAllBytes(path), bank);
    }

    /// <summary>Scan bank data already in memory and merge its HIRC objects.</summary>
    public int AddBankBytes(byte[] raw, string bank = "")
    {
        var count = 0;
        uint bankVersion = 0;
        var offset = 0;
        while (offset + 8 <= raw.Length)
        {
            var tag = raw.AsSpan(offset, 4);
            var size = U32(raw, offset + 4);
            if (tag.SequenceEqual("BKHD"u8) && size >= 8)
            {
                if (offset + 12 <= raw.Length)
                {
                    bankVersion = Version = U32(raw, offset + 8);
                }
            }
            else if (tag.SequenceEqual("DIDX"u8) && size >= 12)
            {
                // header of the inline media table, also the media ids of this
                // bank (used to recognise music track sources)
                var end = offset + 8 + (int)size - 12;
                for (var pos = offset + 8; pos <= end && pos + 4 <= raw.Length; pos += 12)
                {
                    MediaSids.Add(U32(raw, pos));
                }
            }
            else if (tag.SequenceEqual("HIRC"u8) && size >= 4)
            {
                var bas = offset + 8;
                var items = (int)U32(raw, bas);
                var pos = bas + 4;
                for (var i = 0; i < items; i++)
                {
                    if (pos + 5 > raw.Length)
                    {
                        break;
                    }
                    var hircType = raw[pos];
                    var itemSize = (int)U32(raw, pos + 1);
                    var body = pos + 5;
                    if (body + 4 > raw.Length)
                    {
                        break;
                    }
                    var objId = U32(raw, body);
                    var length = Math.Min(itemSize, raw.Length - body);
                    Objects.TryAdd(objId, new HircObject(hircType, bank, raw.AsSpan(body, length).ToArray())
                        { BankVersion = bankVersion });
                    count++;
                    pos = body + itemSize;
                }
            }
            offset += 8 + (int)size;
        }
        return count;
    }

    /// <summary>Collect every media source id reachable from a HIRC object.</summary>
    public HashSet<uint> Sources(uint objId) => Walk(objId, []);

    private HashSet<uint> Walk(uint objId, HashSet<uint> seen)
    {
        if (_sourcesCache.TryGetValue(objId, out var cached))
        {
            return cached;
        }
        if (seen.Contains(objId) || !Objects.TryGetValue(objId, out var obj))
        {
            return [];
        }

        var data = obj.Data;
        var result = new HashSet<uint>();
        var nextSeen = new HashSet<uint>(seen) { objId };
        if (obj.HircType == HircEvent)
        {
            foreach (var actionId in EventActionIds(this, objId))
            {
                result.UnionWith(Walk(actionId, nextSeen));
            }
        }
        else if (obj.HircType == HircSound)
        {
            var sid = data.Length >= SoundSourceOffset + 4 ? U32(data, SoundSourceOffset) : 0;
            if (sid != 0)
            {
                result.Add(sid);
            }
        }
        else if (obj.HircType == HircAction)
        {
            var target = data.Length >= ActionTargetOffset + 4 ? U32(data, ActionTargetOffset) : 0;
            if (target != 0)
            {
                result.UnionWith(Walk(target, nextSeen));
            }
        }
        else if (obj.HircType == HircMusicTrack)
        {
            result.UnionWith(MusicTrackSources(data, MediaSids));
        }
        else if (HircContainers.Contains(obj.HircType))
        {
            // Container children are stored in a version dependent position,
            // so match any 32-bit value that names another container / sound.
            for (var pos = 4; pos <= data.Length - 4; pos++)
            {
                var value = U32(data, pos);
                if (value == objId || !Objects.TryGetValue(value, out var child))
                {
                    continue;
                }
                if (child.HircType == HircSound || HircContainers.Contains(child.HircType))
                {
                    result.UnionWith(Walk(value, nextSeen));
                }
            }
        }

        _sourcesCache[objId] = result;
        return result;
    }

    /// <summary>Action ids of an event object (v135 layout: u8 count + u32 ids).</summary>
    public static List<uint> EventActionIds(BankDatabase database, uint eventId)
    {
        if (!database.Objects.TryGetValue(eventId, out var obj) || obj.HircType != HircEvent)
        {
            return [];
        }
        var data = obj.Data;
        if (data.Length < 5)
        {
            return [];
        }
        var count = data[4];
        var ids = new List<uint>(count);
        for (var index = 0; index < count; index++)
        {
            if (5 + 4 * index + 4 > data.Length)
            {
                break;
            }
            ids.Add(U32(data, 5 + 4 * index));
        }
        return ids;
    }

    private static HashSet<uint> MusicTrackSources(byte[] data, HashSet<uint> mediaSids)
    {
        // Media source ids of a music track (layout from wwiser's parser). The
        // first source sits at a fixed offset; any further source or playlist
        // entry has variable length (plugin params), so the remaining payload is
        // scanned for ids that are actually present in the bank's media table.
        var sids = new HashSet<uint>();
        if (data.Length >= MusicTrackSourceIdOffset + 4)
        {
            var sid = U32(data, MusicTrackSourceIdOffset);
            if (sid != 0)
            {
                sids.Add(sid);
            }
        }
        for (var pos = MusicTrackFirstSourceOffset; pos <= data.Length - 4; pos++)
        {
            var value = U32(data, pos);
            if (mediaSids.Contains(value))
            {
                sids.Add(value);
            }
        }
        return sids;
    }

    private static uint U32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
}

/// <summary>Helpers for scanning bank folders (bank_scan.py).</summary>
public static class BankScan
{
    /// <summary>Scan every *.bnk in a folder (recursively) into a database.</summary>
    public static BankDatabase ScanBankDir(string bankDir)
    {
        var database = new BankDatabase();
        var paths = new List<string>();
        if (Directory.Exists(bankDir))
        {
            foreach (var name in Directory.EnumerateFiles(bankDir, "*", SearchOption.AllDirectories))
            {
                if (name.EndsWith(".bnk", StringComparison.OrdinalIgnoreCase))
                {
                    paths.Add(name);
                }
            }
        }
        paths.Sort(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            try
            {
                database.AddBank(path);
            }
            catch (Exception exc)
            {
                Log.Error($"Wwise: failed to scan bank {path}: {exc.Message}");
            }
        }
        Log.Info($"Wwise: scanned {paths.Count} bank(s), {database.Objects.Count} HIRC objects " +
                 $"(bank version {database.Version})");
        return database;
    }
}

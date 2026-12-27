using System.Buffers.Binary;

namespace NeoXtractor.Core.Audio.Wwise.Mapping;

internal sealed class WwisePreviewPlaylist
{
    private const int RandomSequence = 5;
    private const ushort Play = 0x0403;
    private readonly Dictionary<uint, int> _lastPlayed = [];

    internal IEnumerable<uint> Candidates(BankDatabase database, uint eventId, bool probe, AudioEventSwitch? selection)
    {
        foreach (var actionId in BankDatabase.EventActionIds(database, eventId))
        {
            if (!database.Objects.TryGetValue(actionId, out var action) || action.HircType != BankDatabase.HircAction ||
                action.Data.Length < 10 || U16(action.Data, 4) != Play) continue;
            var targetId = U32(action.Data, 6);
            if (!database.Objects.TryGetValue(targetId, out var target)) continue;
            if (target.HircType == 6 && target.BankVersion == 135)
            {
                targetId = ReadSwitch(database, target.Data, selection);
                if (targetId == 0 || !database.Objects.TryGetValue(targetId, out target)) continue;
            }
            if (SoundId(target) is { } single)
            {
                yield return single;
                continue;
            }
            if (target.HircType == RandomSequence && target.BankVersion == 135 &&
                ReadPlaylist(database, target.Data) is { } list)
            {
                var previous = _lastPlayed.GetValueOrDefault(targetId, -1);
                var start = probe ? 0 : list.Select(previous);
                for (var i = 0; i < list.Items.Length; i++)
                {
                    var index = (start + i) % list.Items.Length;
                    if (!probe) _lastPlayed[targetId] = index;
                    yield return list.Items[index].Media;
                }
                continue;
            }
            // A switch or layer may need runtime parameters. Do not choose an arbitrary descendant.
            var sources = database.Sources(targetId);
            if (sources.Count == 1) yield return sources.Single();
        }
    }

    private static uint ReadSwitch(BankDatabase database, byte[] data, AudioEventSwitch? selection)
    {
        // After the variable-length node settings, switches list their children, value maps
        // and per-child parameters. Validate the whole tail before using any one branch.
        for (var offset = 14; offset <= Math.Min(data.Length - 20, 8192); offset++)
        {
            var count = U32(data, offset);
            if (count is 0 or > 1024 || offset + 12 + 4L * count > data.Length ||
                data[offset - 10] > 1 || data[offset - 1] > 1) continue;
            var group = U32(data, offset - 9);
            var fallback = U32(data, offset - 5);
            var wanted = selection is { } s && s.Group == group && data[offset - 10] == 0 ? s.Value : fallback;
            if (wanted == 0) continue;
            var pos = offset + 4 + (int)count * 4;
            var groups = U32(data, pos);
            if (groups is 0 or > 1024 || pos + 8 + 8L * groups > data.Length) continue;
            var children = new HashSet<uint>();
            for (var i = offset + 4; i < pos; i += 4)
            {
                var id = U32(data, i);
                if (!database.Objects.ContainsKey(id) || !children.Add(id)) break;
            }
            if (children.Count != count) continue;
            pos += 4;
            uint? selected = null;
            uint defaultChild = 0;
            var valid = true;
            for (var i = 0; valid && i < groups; i++)
            {
                if (pos > data.Length - 8) { valid = false; break; }
                var value = U32(data, pos);
                var size = U32(data, pos + 4);
                pos += 8;
                if (size > count || pos + 4L * size > data.Length) { valid = false; break; }
                // Multiple simultaneous children require a mixer and runtime state.
                var child = size == 1 ? U32(data, pos) : 0;
                if (value == wanted) selected = child;
                if (value == fallback) defaultChild = child;
                for (var k = 0; k < size; k++, pos += 4)
                    if (!children.Contains(U32(data, pos))) valid = false;
            }
            if (valid && pos <= data.Length - 4 && pos + 4 + 14L * U32(data, pos) == data.Length)
                return selected ?? defaultChild;
        }
        return 0;
    }

    private sealed record Playlist((uint Media, int Weight)[] Items, bool Sequence, bool AvoidRepeat)
    {
        public int Select(int previous)
        {
            if (Sequence) return (previous + 1) % Items.Length;
            var skip = AvoidRepeat && Items.Length > 1 ? previous : -1;
            long total = 0;
            for (var i = 0; i < Items.Length; i++)
                if (i != skip) total += Items[i].Weight;
            var ticket = Random.Shared.NextInt64(total);
            for (var i = 0; i < Items.Length; i++)
                if (i != skip && (ticket -= Items[i].Weight) < 0) return i;
            throw new InvalidDataException("Invalid Wwise playlist weights.");
        }
    }

    private static Playlist? ReadPlaylist(BankDatabase database, byte[] data)
    {
        // The variable-length node settings are followed by a child table and a weighted playlist.
        // Accept the tail only when both counts and every child ID agree.
        for (var count = 1; count <= Math.Min(4096, (data.Length - 16) / 12); count++)
        {
            var entries = data.Length - count * 8;
            var children = entries - 2 - count * 4;
            if (U16(data, entries - 2) != count || U32(data, children - 4) != count) continue;
            var mode = data[children - 6];
            var flags = data[children - 5];
            if (mode > 1 || (flags & 8) != 0) continue;
            var ids = new HashSet<uint>();
            for (var i = 0; i < count; i++) ids.Add(U32(data, children + i * 4));
            var items = new (uint Media, int Weight)[count];
            var valid = true;
            for (var i = 0; i < count; i++)
            {
                var id = U32(data, entries + i * 8);
                var weight = (flags & 1) == 0 || mode == 1 ? 1 : (int)U32(data, entries + i * 8 + 4);
                if (weight <= 0 || !ids.Remove(id) || !database.Objects.TryGetValue(id, out var child) ||
                    SoundId(child) is not { } media)
                {
                    valid = false;
                    break;
                }
                items[i] = (media, weight);
            }
            if (valid) return new Playlist(items, mode == 1, U16(data, children - 10) != 0);
        }
        return null;
    }

    private static uint? SoundId(HircObject obj) =>
        obj.HircType == BankDatabase.HircSound && obj.Data.Length >= 13 && U32(obj.Data, 9) is > 0 and var id ? id : null;

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
}

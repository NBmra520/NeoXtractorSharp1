using System.Buffers.Binary;
using System.Numerics;
using NeoXtractor.Core.Hashing;

namespace NeoXtractor.Core.Animation;

internal static partial class AclClipReader
{
    private const int HeaderSize = 32;
    private const int SegmentSize = 20;
    private const int Padding = 15;

    private sealed class Track
    {
        internal MotionKey<Quaternion>[] Rotations = [];
        internal MotionKey<Vector3>[] Translations = [];
        internal MotionKey<Vector3>[] Scales = [];
        internal int Skipped { get; private set; }

        internal void Allocate(int component, int count)
        {
            if (component == 0) Rotations = new MotionKey<Quaternion>[count];
            else if (component == 1) Translations = new MotionKey<Vector3>[count];
            else Scales = new MotionKey<Vector3>[count];
        }

        internal void Set(int component, int frame, Vector3 vector, int? keyIndex = null)
        {
            var index = keyIndex ?? frame;
            if (!float.IsFinite(vector.LengthSquared()))
            {
                Skipped++;
                return;
            }
            if (component == 0)
            {
                // Quantization can put XYZ outside the unit sphere. ACL restores |W²| before normalization.
                var w2 = 1f - vector.X * vector.X - vector.Y * vector.Y - vector.Z * vector.Z;
                var q = new Quaternion(vector, MathF.Sqrt(MathF.Abs(w2)));
                if (!float.IsFinite(q.LengthSquared()))
                {
                    Skipped++;
                    return;
                }
                Rotations[index] = new(frame, Quaternion.Normalize(q));
            }
            else if (component == 1) Translations[index] = new(frame, vector);
            else Scales[index] = new(frame, vector);
        }

        internal JointMotion Finish(string name)
        {
            if (Skipped == 0) return new(name, Translations, Rotations, Scales);
            // Preserve original frame positions so sampling interpolates across missing keys.
            return new(name, Translations.OfType<MotionKey<Vector3>>().ToArray(),
                Rotations.OfType<MotionKey<Quaternion>>().ToArray(), Scales.OfType<MotionKey<Vector3>>().ToArray());
        }
    }

    private readonly record struct Channel(Track Track, int Component, Vector3 Min, Vector3 Extent);

    internal static JointMotion[] Read(ReadOnlySpan<byte> body, string[] names, CancellationToken token, out float rate,
        out int skipped)
    {
        if (body.Length < 16 + HeaderSize + Padding || U32(body, 0) != body.Length)
            throw new InvalidDataException("Invalid ACL clip size.");
        var modern = U32(body, 8) == 0xac11ac11;
        if (U16(body, 12) != (modern ? 10 : 4) || body[14] != 0)
            throw new NotSupportedException($"Unsupported ACL clip version {U16(body, 12)} or algorithm {body[14]}.");
        var hash = Fnv.Offset;
        for (var i = 8; i < body.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            hash = unchecked((hash ^ body[i]) * Fnv.Prime);
        }
        if (hash != U32(body, 4)) throw new InvalidDataException("ACL clip checksum mismatch.");
        if (modern) return ReadTransforms(body, names, token, out rate, out skipped);

        // All internal offsets are relative to the clip header, following the 16-byte envelope.
        var clip = body[16..];
        var segments = U16(clip, 2);
        var frames = (int)U32(clip, 12);
        rate = F32(clip, 16);
        if (U16(clip, 0) != names.Length || segments == 0 ||
            frames < segments || frames > 1_000_000 || !float.IsFinite(rate) || rate <= 0 || rate > 1000)
            throw new InvalidDataException("Invalid ACL track count or timing.");
        if (clip[4] != 4 || clip[5] != 3 || clip[6] != 3 || clip[7] != 7 || clip[8] is not (0 or 7) ||
            clip[9] > 1 || clip[10] > 1)
            throw new NotSupportedException("Unsupported ACL rotation, vector or range format.");

        var components = 2 + clip[9];
        var defaultScale = new Vector3(clip[10]);
        var maskBytes = (names.Length * components + 31) / 32 * 4;
        var defaults = HeaderSize + segments * SegmentSize;
        var constants = defaults + maskBytes;
        var valueStart = constants + maskBytes;
        if (U16(clip, 20) != HeaderSize || U16(clip, 22) != defaults ||
            U16(clip, 24) != constants || valueStart > clip.Length - Padding)
            throw new InvalidDataException("Invalid ACL track masks.");

        var constantCount = 0;
        var animatedCount = 0;
        for (var i = 0; i < names.Length * components; i++)
        {
            var constant = IsSet(clip, constants, i);
            if (IsSet(clip, defaults, i))
            {
                if (!constant) throw new InvalidDataException("Invalid ACL default track.");
            }
            else if (constant) constantCount++;
            else animatedCount++;
        }
        var rangeStart = valueStart + constantCount * 12;
        var end = rangeStart + animatedCount * 24;
        if (U16(clip, 26) != (constantCount == 0 ? ushort.MaxValue : valueStart) ||
            U16(clip, 28) != rangeStart || end > clip.Length - Padding || (long)animatedCount * frames > 4_000_000)
            throw new InvalidDataException("Invalid or excessive ACL track data.");

        var tracks = new Track[names.Length];
        var channels = new Channel[animatedCount];
        var active = 0;
        for (var bone = 0; bone < names.Length; bone++)
        {
            token.ThrowIfCancellationRequested();
            var track = new Track();
            for (var component = 0; component < components; component++)
            {
                var index = bone * components + component;
                if (!IsSet(clip, constants, index))
                {
                    track.Allocate(component, frames);
                    channels[active++] = new(track, component, Float3(clip, rangeStart), Float3(clip, rangeStart + 12));
                    rangeStart += 24;
                    continue;
                }
                track.Allocate(component, 1);
                if (IsSet(clip, defaults, index))
                    track.Set(component, 0, component == 2 ? defaultScale : Vector3.Zero);
                else
                {
                    track.Set(component, 0, Float3(clip, valueStart));
                    valueStart += 12;
                }
            }
            if (components == 2) track.Scales = [new(0, defaultScale)];
            tracks[bone] = track;
        }
        var frame = 0;
        for (var i = 0; i < segments; i++)
        {
            token.ThrowIfCancellationRequested();
            var header = clip.Slice(HeaderSize + i * SegmentSize, SegmentSize);
            var count = (int)U32(header, 0);
            if (count <= 0 || count > frames - frame) throw new InvalidDataException("Invalid ACL segment duration.");
            end = DecodeSegment(clip, header, channels, frame, count, end, token);
            frame += count;
        }
        if (frame != frames || end != clip.Length - Padding)
            throw new InvalidDataException("ACL sample count or payload size mismatch.");
        var result = new JointMotion[names.Length];
        skipped = 0;
        for (var i = 0; i < tracks.Length; i++)
        {
            skipped += tracks[i].Skipped;
            result[i] = tracks[i].Finish(names[i]);
        }
        return result;
    }

    private static int DecodeSegment(ReadOnlySpan<byte> clip, ReadOnlySpan<byte> header, Channel[] channels,
        int first, int count, int offset, CancellationToken token)
    {
        var stride = (int)U32(header, 4);
        if (channels.Length == 0)
        {
            if (stride != 0 || U32(header, 8) != uint.MaxValue || U32(header, 12) != uint.MaxValue ||
                U32(header, 16) != uint.MaxValue) throw new InvalidDataException("Unexpected ACL animated tracks.");
            return offset;
        }
        var reduced = clip[8] != 0;
        var range = (offset + channels.Length + 1) & ~1;
        var start = ((reduced ? range + channels.Length * 6 : offset + channels.Length) + 3) & ~3;
        var end = start + ((long)stride * count + 7) / 8;
        if (stride < 0 || end > clip.Length - Padding || U32(header, 8) != offset ||
            U32(header, 12) != (reduced ? (uint)range : uint.MaxValue) ||
            U32(header, 16) != (stride == 0 ? uint.MaxValue : (uint)start))
            throw new InvalidDataException("Invalid ACL segment offsets.");

        var used = 0;
        foreach (var channel in channels)
        {
            var rate = clip[offset++];
            var width = rate switch
            {
                0 when reduced => 0,
                >= 1 and <= 17 => rate + 2,
                18 => 32,
                _ => throw new InvalidDataException("Invalid ACL bit rate.")
            };
            if (used + width * 3 > stride) throw new InvalidDataException("ACL frame exceeds its stride.");
            var min = Vector3.Zero;
            var extent = Vector3.One;
            if (reduced && width is > 0 and < 32)
            {
                min = Byte3(clip, range);
                extent = Byte3(clip, range + 3);
            }
            // Rate zero stores one normalized value in place of this segment's range.
            var fixedValue = width == 0
                ? new Vector3(U16(clip, range), U16(clip, range + 2), U16(clip, range + 4)) * (1f / 65535f)
                : Vector3.Zero;
            for (var f = 0; f < count; f++)
            {
                if ((f & 1023) == 0) token.ThrowIfCancellationRequested();
                var value = fixedValue;
                if (width != 0)
                {
                    var bit = start * 8 + f * stride + used;
                    value = new Vector3(ReadComponent(clip, bit, width), ReadComponent(clip, bit + width, width),
                        ReadComponent(clip, bit + width * 2, width));
                    value = value * extent + min;
                }
                if (width != 32) value = value * channel.Extent + channel.Min;
                channel.Track.Set(channel.Component, first + f, value);
            }
            used += width * 3;
            range += 6;
        }
        if (used != stride) throw new InvalidDataException("ACL frame stride mismatch.");
        return (int)end;
    }

    private static float ReadComponent(ReadOnlySpan<byte> clip, int bit, int width)
    {
        // Packed samples are MSB-first. The validated clip padding covers the final unaligned read.
        var word = BinaryPrimitives.ReadUInt64BigEndian(clip[(bit >> 3)..]);
        var mask = (1UL << width) - 1;
        var value = (uint)((word >> (64 - width - (bit & 7))) & mask);
        return width == 32 ? BitConverter.UInt32BitsToSingle(value) : value * (1f / (uint)mask);
    }

    private static bool IsSet(ReadOnlySpan<byte> data, int start, int index) =>
        (U32(data, start + (index / 32) * 4) & (0x80000000u >> (index % 32))) != 0;

    private static Vector3 Byte3(ReadOnlySpan<byte> data, int i) =>
        new Vector3(data[i], data[i + 1], data[i + 2]) * (1f / 255f);
    private static Vector3 Float3(ReadOnlySpan<byte> data, int i) => new(F32(data, i), F32(data, i + 4), F32(data, i + 8));
    private static float F32(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadSingleLittleEndian(data[i..]);
    private static ushort U16(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
    private static uint U32(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
}

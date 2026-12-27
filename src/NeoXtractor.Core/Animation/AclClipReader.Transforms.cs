using System.Numerics;

namespace NeoXtractor.Core.Animation;

internal static partial class AclClipReader
{
    private readonly record struct Segment(int First, int Count, uint Mask, int Samples, int Formats,
        int Ranges, int Values, int Stride, int RotationBits, int TranslationBits);

    private static JointMotion[] ReadTransforms(ReadOnlySpan<byte> body, string[] names, CancellationToken token,
        out float rate, out int skipped)
    {
        if (body.Length < 32 + 52 + Padding || U32(body, 16) != names.Length)
            throw new InvalidDataException("Invalid ACL transform header.");
        var frames = (int)U32(body, 20);
        rate = F32(body, 24);
        var flags = U32(body, 28);
        if (body[15] != 12 || (flags & ~0x40000401u) != 0x23e)
            throw new NotSupportedException($"Unsupported ACL track type {body[15]} or transform flags 0x{flags:x}.");
        var components = (flags & 1) != 0 ? 3 : 2;
        var stripped = (flags & 0x400) != 0;
        var wrap = (flags & 0x40000000) != 0;
        var clip = body[32..];
        var segments = (int)U32(clip, 0);
        if (frames is <= 0 or > 1_000_000 || segments is <= 0 or > 65535 || segments > frames ||
            !float.IsFinite(rate) || rate <= 0 || rate > 1000)
            throw new InvalidDataException("Invalid ACL transform timing.");

        var masks = (names.Length + 15) / 16;
        var headers = 52 + (segments > 1 ? 4 * (segments + 1) : 0);
        var types = headers + (stripped ? 20 : 16) * segments;
        var constants = types + masks * 4 * components;
        if (constants > clip.Length - Padding || U32(clip, 36) != headers ||
            U32(clip, 40) != types || U32(clip, 44) != constants)
            throw new InvalidDataException("Invalid ACL transform offsets.");
        var animated = new int[3];
        var fixedCounts = new int[3];
        for (var i = 0; i < 3; i++)
        {
            var a = U32(clip, 8 + i * 4);
            var c = U32(clip, 20 + i * 4);
            if (a + (long)c > (i < components ? names.Length : 0))
                throw new InvalidDataException("Invalid ACL component count.");
            animated[i] = (int)a;
            fixedCounts[i] = (int)c;
        }
        var ranges = constants + 12 * fixedCounts.Sum();
        var payload = ranges + 24 * animated.Sum();
        var paddedRotations = (animated[0] + 3) & ~3;
        var formatCount = paddedRotations + animated[1] + animated[2];
        if (U32(clip, 48) != ranges || U32(clip, 4) != formatCount || payload > clip.Length - Padding)
            throw new InvalidDataException("Invalid ACL transform data size.");
        var blocks = ReadSegments(clip, segments, headers, payload, frames, formatCount, stripped);
        var samples = blocks.Sum(s => s.Samples);
        if ((long)frames * animated.Sum() > 4_000_000) throw new InvalidDataException("Excessive ACL sample count.");

        var tracks = new Track[names.Length];
        for (var i = 0; i < tracks.Length; i++)
        {
            tracks[i] = new Track();
            if (components == 2) tracks[i].Scales = [new(0, Vector3.One)];
        }
        var channels = new List<Channel>(animated.Sum());
        for (var component = 0; component < components; component++)
        {
            token.ThrowIfCancellationRequested();
            var fixedIndex = 0;
            var animIndex = 0;
            for (var i = 0; i < tracks.Length; i++)
            {
                var state = U32(clip, types + (masks * component + i / 16) * 4) >> (30 - 2 * (i % 16)) & 3;
                var track = tracks[i];
                track.Allocate(component, state == 2 ? samples + (wrap ? 1 : 0) : 1);
                if (state == 0) track.Set(component, 0, component == 2 ? Vector3.One : Vector3.Zero);
                else if (state == 1 && fixedIndex < fixedCounts[component])
                {
                    var value = component == 0
                        ? RotationBlock(clip, constants, fixedIndex, fixedCounts[0], false, false)
                        : Float3(clip, constants + fixedIndex * 12);
                    track.Set(component, 0, value);
                    fixedIndex++;
                }
                else if (state == 2 && animIndex < animated[component])
                {
                    var min = component == 0 ? RotationBlock(clip, ranges, animIndex, animated[0], true, false)
                        : Float3(clip, ranges + animIndex * 24);
                    var extent = component == 0 ? RotationBlock(clip, ranges, animIndex, animated[0], true, true)
                        : Float3(clip, ranges + animIndex * 24 + 12);
                    channels.Add(new(track, component, min, extent));
                    animIndex++;
                }
                else throw new InvalidDataException("Invalid ACL sub-track assignment.");
            }
            if (fixedIndex != fixedCounts[component] || animIndex != animated[component])
                throw new InvalidDataException("ACL sub-track count mismatch.");
            constants += fixedIndex * 12;
            ranges += animIndex * 24;
        }

        var dest = 0;
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            DecodeBlock(clip, block, channels, paddedRotations - animated[0], stripped, segments > 1, dest, token);
            dest += block.Samples;
        }
        skipped = 0;
        var result = new JointMotion[names.Length];
        for (var i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i];
            if (wrap)
            {
                CloseLoop(track.Rotations, frames);
                CloseLoop(track.Translations, frames);
                CloseLoop(track.Scales, frames);
            }
            skipped += track.Skipped;
            result[i] = track.Finish(names[i]) with { LinearRotation = true };
        }
        return result;
    }

    private static void CloseLoop<T>(MotionKey<T>[] keys, int frame)
    {
        if (keys.Length > 1 && keys[0] is { } first) keys[^1] = new(frame, first.Value);
    }

    // Rotation floats are grouped XXXX YYYY ZZZZ, with a shorter last group when needed.
    private static Vector3 RotationBlock(ReadOnlySpan<byte> clip, int offset, int index, int count,
        bool range, bool extent)
    {
        var group = index & ~3;
        var stride = Math.Min(4, count - group) * 4;
        var pos = offset + group * (range ? 24 : 12) + (index - group) * 4 + (extent ? stride * 3 : 0);
        return new(F32(clip, pos), F32(clip, pos + stride), F32(clip, pos + stride * 2));
    }

    private static Segment[] ReadSegments(ReadOnlySpan<byte> clip, int count, int headers, int offset,
        int frames, int formatCount, bool stripped)
    {
        var result = new Segment[count];
        var expected = 0;
        for (var i = 0; i < count; i++)
        {
            var p = headers + i * (stripped ? 20 : 16);
            var first = count > 1 ? (int)U32(clip, 52 + i * 4) : 0;
            var next = i + 1 < count ? (int)U32(clip, 56 + i * 4) : frames;
            var size = next - first;
            var stride = (int)U32(clip, p);
            var rBits = (int)U32(clip, p + 4);
            var tBits = (int)U32(clip, p + 8);
            if (first != expected || next <= first || next > frames || (stripped && size > 32) ||
                rBits < 0 || tBits < 0 || (long)rBits + tBits > stride || U32(clip, p + 12) != offset)
                throw new InvalidDataException("Invalid ACL segment header.");
            var mask = stripped ? U32(clip, p + 16) : uint.MaxValue;
            if (stripped && ((mask >> 31) == 0 || (mask & (1u << (32 - size))) == 0 ||
                (mask & ~(uint.MaxValue << (32 - size))) != 0))
                throw new InvalidDataException("Invalid ACL keyframe mask.");
            var samples = stripped ? BitOperations.PopCount(mask) : size;
            var ranges = (offset + formatCount + 1) & ~1;
            var values = (ranges + (count > 1 ? formatCount * 6 : 0) + 3) & ~3;
            var end = values + ((long)stride * samples + 7) / 8;
            if (end > clip.Length - Padding) throw new InvalidDataException("Truncated ACL segment.");
            result[i] = new(first, size, mask, samples, offset, ranges, values, stride, rBits, tBits);
            expected = next;
            offset = (int)end;
        }
        if (offset != clip.Length - Padding) throw new InvalidDataException("ACL payload size mismatch.");
        return result;
    }

    private static void DecodeBlock(ReadOnlySpan<byte> clip, Segment block, List<Channel> channels,
        int rotationPadding, bool stripped, bool reduced, int dest, CancellationToken token)
    {
        Span<int> bits = stackalloc int[3];
        bits.Clear();
        var used = 0;
        for (var index = 0; index < channels.Count; index++)
        {
            var channel = channels[index];
            var rotation = channel.Component == 0;
            var slot = rotation ? index : index + rotationPadding;
            int width = clip[block.Formats + slot];
            if (width == 31) width = 32;
            if (width > 32 || (width == 0 && !reduced) || used + width * 3 > block.Stride)
                throw new InvalidDataException("Invalid ACL sample width.");
            var pos = block.Ranges + (rotation ? (index & ~3) * 6 + index % 4 : slot * 6);
            var min = Vector3.Zero;
            var extent = Vector3.One;
            if (width == 0)
            {
                min = rotation
                    ? new Vector3(clip[pos] * 256 + clip[pos + 4], clip[pos + 8] * 256 + clip[pos + 12],
                        clip[pos + 16] * 256 + clip[pos + 20])
                    : new Vector3(U16(clip, pos), U16(clip, pos + 2), U16(clip, pos + 4));
                min *= 1f / 65535f;
            }
            else if (reduced && width < 32)
            {
                min = rotation ? RotationBytes(clip, pos) : Byte3(clip, pos);
                extent = rotation ? RotationBytes(clip, pos + 12) : Byte3(clip, pos + 3);
            }

            var key = 0;
            for (var f = 0; f < block.Count; f++)
            {
                if (stripped && (block.Mask & (0x80000000u >> f)) == 0) continue;
                if ((f & 1023) == 0) token.ThrowIfCancellationRequested();
                var value = min;
                if (width > 0)
                {
                    var bit = block.Values * 8 + block.Stride * key + used;
                    value = new Vector3(ReadComponent(clip, bit, width), ReadComponent(clip, bit + width, width),
                        ReadComponent(clip, bit + 2 * width, width)) * extent + min;
                }
                if (width != 32) value = value * channel.Extent + channel.Min;
                channel.Track.Set(channel.Component, block.First + f, value, dest + key++);
            }
            bits[channel.Component] += width * 3;
            used += width * 3;
        }
        if (used != block.Stride || bits[0] != block.RotationBits || bits[1] != block.TranslationBits)
            throw new InvalidDataException("ACL component stride mismatch.");
    }

    private static Vector3 RotationBytes(ReadOnlySpan<byte> clip, int pos) =>
        new Vector3(clip[pos], clip[pos + 4], clip[pos + 8]) * (1f / 255f);
}

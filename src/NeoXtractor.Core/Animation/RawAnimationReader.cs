using System.Numerics;
using System.Buffers.Binary;
using System.Text;

namespace NeoXtractor.Core.Animation;

public sealed record MotionKey<T>(double Frame, T Value);

public sealed record JointMotion(string Name, IReadOnlyList<MotionKey<Vector3>> Translation,
    IReadOnlyList<MotionKey<Quaternion>> Rotation, IReadOnlyList<MotionKey<Vector3>> Scale)
{
    internal bool LinearRotation { get; init; }

    public JointTransform Sample(double frame, JointTransform rest) => new(
        SampleKeys(Translation, frame, rest.Translation, Vector3.Lerp),
        SampleKeys(Rotation, frame, rest.Rotation, LinearRotation ? Quaternion.Lerp : Quaternion.Slerp),
        SampleKeys(Scale, frame, rest.Scale, Vector3.Lerp));

    private static T SampleKeys<T>(IReadOnlyList<MotionKey<T>> keys, double frame, T fallback,
        Func<T, T, float, T> interpolate)
    {
        if (keys.Count == 0) return fallback;
        if (frame <= keys[0].Frame) return keys[0].Value;
        if (frame >= keys[^1].Frame) return keys[^1].Value;
        var lo = 0;
        var hi = keys.Count - 1;
        while (hi - lo > 1)
        {
            var mid = lo + (hi - lo) / 2;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }
        var fraction = (float)((frame - keys[lo].Frame) / (keys[hi].Frame - keys[lo].Frame));
        return interpolate(keys[lo].Value, keys[hi].Value, fraction);
    }
}

public sealed record NativeMotion(string Name, string SkeletonPath, double FramesPerSecond, double Duration,
    bool Loop, IReadOnlyList<JointMotion> Tracks)
{
    public int SkippedKeys { get; init; }
    public int UnnamedTracks { get; init; }
}

public static partial class RawAnimationReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static NativeMotion Parse(ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        if (data.Length > 128 * 1024 * 1024) throw new InvalidDataException("Motion file is too large.");
        var reader = new Cursor(data);
        if (!reader.Take(8).SequenceEqual("RAWANIMA"u8)) throw new InvalidDataException("Invalid motion signature.");
        var size = reader.U64();
        var version = reader.U32();
        var offset = reader.Length32();
        reader.Take(16);
        var skeleton = reader.String();
        if (size != (ulong)data.Length || offset < reader.Position || offset > data.Length)
            throw new InvalidDataException("Invalid motion header or file length.");

        reader = new Cursor(data[offset..]);
        ReadOnlySpan<byte> head = default, names = default, body = default;
        var tags = new HashSet<uint>();
        while (reader.Remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var tag = reader.U32();
            var section = reader.Take(reader.Length32());
            if (!tags.Add(tag)) throw new InvalidDataException("Duplicate motion section.");
            if (tag == BinaryPrimitives.ReadUInt32LittleEndian("HEAD"u8)) head = section;
            else if (tag == BinaryPrimitives.ReadUInt32LittleEndian("NAME"u8)) names = section;
            else if (tag == BinaryPrimitives.ReadUInt32LittleEndian("DATA"u8)) body = section;
        }
        if (head.IsEmpty || names.IsEmpty || body.IsEmpty)
            throw new InvalidDataException("Required motion sections are missing.");

        var h = new Cursor(head);
        var fps = h.F32();
        var duration = h.F32();
        var loop = h.Byte() != 0;
        h.Take(3);
        var packing = h.Byte();
        h.Take(5);
        if (!float.IsFinite(fps) || fps <= 0 || fps > 1000 ||
            !float.IsFinite(duration) || duration < 0 || duration > 86400)
            throw new InvalidDataException("Invalid motion timing.");

        var n = new Cursor(names);
        var count = n.Length32();
        if (count < 1 || count > 16385 || count > n.Remaining / 4)
            throw new InvalidDataException("Invalid motion track count.");
        var name = n.String();
        var joints = new string[count - 1];
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < joints.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var joint = n.String();
            if (joint.Length > 0 && !unique.Add(joint))
                throw new InvalidDataException("Duplicate motion joint name.");
            joints[i] = joint;
        }
        if (name.Length == 0 || !AllZero(n.Take(n.Remaining)))
            throw new InvalidDataException("Invalid motion name table.");

        var skipped = 0;
        NativeMotion Finish(JointMotion[] tracks, double sampleRate)
        {
            // Unnamed tracks still occupy channel slots in the encoded clip.
            var named = unique.Count == tracks.Length ? tracks : tracks.Where(t => t.Name.Length > 0).ToArray();
            return new(name, skeleton, sampleRate, duration, loop, named)
            {
                SkippedKeys = skipped,
                UnnamedTracks = tracks.Length - named.Length
            };
        }
        if (version == 1 && head.Length >= 45 && head.Slice(40, 5).SequenceEqual("SNode"u8))
            return Finish(ReadPoseTracks(head, body, joints, fps, token), fps);
        if (body.Length >= 12)
        {
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
            if (tag is 0xac10ac10 or 0xac11ac11)
            {
                var decoded = AclClipReader.Read(body, joints, token, out var sampleRate, out skipped);
                return Finish(decoded, sampleRate);
            }
        }
        if (packing is not (0 or 2)) throw new NotSupportedException("Unsupported motion transform packing.");
        var b = new Cursor(body);
        if (b.Byte() != 4) throw new NotSupportedException("Unsupported motion data layout.");
        var tracks = new JointMotion[joints.Length];
        for (var i = 0; i < tracks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var translation = Vectors(ref b, ref skipped);
            var scale = Vectors(ref b, ref skipped);
            var rotation = Rotations(ref b);
            tracks[i] = new(joints[i], translation, rotation, scale);
        }
        if (!AllZero(b.Take(b.Remaining)))
            throw new InvalidDataException("Unexpected trailing motion data.");
        return Finish(tracks, fps);
    }

    private static MotionKey<Vector3>[] Vectors(ref Cursor reader, ref int skipped)
    {
        var count = reader.U16();
        if (count > reader.Remaining / 8) throw new InvalidDataException("Truncated motion vector track.");
        var result = new MotionKey<Vector3>[count];
        var valid = 0;
        for (var i = 0; i < count; i++)
        {
            var frame = reader.U16();
            var v = new Vector3(reader.Half(), reader.Half(), reader.Half());
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            {
                skipped++;
                continue;
            }
            result[valid++] = new(frame, v);
        }
        if (valid != count) Array.Resize(ref result, valid);
        return SortKeys(result);
    }

    private static MotionKey<Quaternion>[] Rotations(ref Cursor reader)
    {
        var count = reader.U16();
        if (count > reader.Remaining / 6) throw new InvalidDataException("Truncated motion rotation track.");
        var result = new MotionKey<Quaternion>[count];
        for (var i = 0; i < count; i++)
            result[i] = new(reader.U16(), DecodeRotation(reader.U32()));
        return SortKeys(result);
    }

    private static MotionKey<T>[] SortKeys<T>(MotionKey<T>[] keys) =>
        keys.GroupBy(key => key.Frame).Select(group => group.Last()).OrderBy(key => key.Frame).ToArray();

    private static Quaternion DecodeRotation(uint packed)
    {
        var omitted = (int)(packed >> 30);
        Span<float> components = stackalloc float[4];
        var sum = 0f;
        for (var i = 0; i < 3; i++)
        {
            int slot = (omitted + 3 - i) & 3;
            var code = (packed >> (10 * i)) & 1023u;
            var value = (code / 511.5f - 1f) * (1f / MathF.Sqrt(2f));
            components[slot] = value;
            sum += value * value;
        }
        if (sum > 1.01f) throw new InvalidDataException("Invalid packed rotation.");
        components[omitted] = MathF.Sqrt(MathF.Max(0f, 1f - sum));
        return Quaternion.Normalize(new Quaternion(components[0], components[1], components[2], components[3]));
    }

    private static bool AllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
            if (value != 0) return false;
        return true;
    }

    private ref struct Cursor
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private int _position;
        public Cursor(ReadOnlySpan<byte> bytes) => _bytes = bytes;
        public int Position => _position;
        public int Remaining => _bytes.Length - _position;
        public ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > Remaining) throw new InvalidDataException("Truncated motion data.");
            var result = _bytes.Slice(_position, length);
            _position += length;
            return result;
        }
        public byte Byte() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        public float Half() => (float)BitConverter.UInt16BitsToHalf(U16());
        public int Length32()
        {
            var value = U32();
            if (value > int.MaxValue) throw new InvalidDataException("Motion field is too large.");
            return (int)value;
        }
        public string String()
        {
            var length = Length32();
            if (length > 65536) throw new InvalidDataException("Motion string is too long.");
            try { return Utf8.GetString(Take(length)).TrimEnd('\0'); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid motion string.", ex); }
        }
    }
}

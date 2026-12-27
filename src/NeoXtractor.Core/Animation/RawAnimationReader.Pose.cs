using System.Numerics;

namespace NeoXtractor.Core.Animation;

public static partial class RawAnimationReader
{
    private static JointMotion[] ReadPoseTracks(ReadOnlySpan<byte> head, ReadOnlySpan<byte> body,
        string[] joints, float fps, CancellationToken token)
    {
        var meta = new Cursor(head[28..]);
        var length = meta.Length32();
        var count = meta.Length32();
        var schema = new Cursor(meta.Take(length));
        if (count != joints.Length || !AllZero(meta.Take(meta.Remaining)))
            throw new InvalidDataException("Invalid pose track header.");
        RequireNode(ref schema, "SNode", "AnimationClip", 3);
        RequireNode(ref schema, "SNode", "PoseTrack", 2);
        if (ReadArrayCount(ref schema, 4) != count) throw new InvalidDataException("Invalid pose joint map.");
        RequireNode(ref schema, "DNode", "RelatedJointIndex", count);
        var data = new Cursor(body);
        data.Take(AlignedSize(count, 4));
        var result = new JointMotion[count];
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            RequireNode(ref schema, "SNode", "TransformTrack", 6);
            var positions = ReadFloatKeys<Vector3>(ref schema, ref data, fps, 12, ReadVector, token);
            var rotations = ReadFloatKeys<Quaternion>(ref schema, ref data, fps, 16, ReadRotation, token);
            var scales = ReadFloatKeys<Vector3>(ref schema, ref data, fps, 12, ReadVector, token);
            result[i] = new(joints[i], positions, rotations, scales);
        }
        if (schema.String() != "Empty" || schema.String() != "Empty" || schema.Remaining != 0 || data.Remaining != 0)
            throw new InvalidDataException("Unexpected trailing pose data.");
        return result;
    }

    private delegate T ReadValue<T>(ref Cursor cursor);

    private static MotionKey<T>[] ReadFloatKeys<T>(ref Cursor schema, ref Cursor data, float fps, int stride,
        ReadValue<T> read, CancellationToken token)
    {
        var count = ReadArrayCount(ref schema, 4);
        if (ReadArrayCount(ref schema, stride) != count)
            throw new InvalidDataException("Mismatched pose time and value counts.");
        var times = new Cursor(data.Take(AlignedSize(count, 4)));
        var values = new Cursor(data.Take(AlignedSize(count, stride)));
        var keys = new MotionKey<T>[count];
        for (var i = 0; i < count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            // Authored key times can fall between samples, even within the same frame.
            var frame = (double)times.F32() * fps;
            if (!double.IsFinite(frame) || frame < 0 || frame > 86_400_000 ||
                (i > 0 && frame <= keys[i - 1].Frame))
                throw new InvalidDataException("Invalid pose key time.");
            keys[i] = new(frame, read(ref values));
        }
        return keys;
    }

    private static Vector3 ReadVector(ref Cursor data)
    {
        var value = new Vector3(data.F32(), data.F32(), data.F32());
        if (!float.IsFinite(value.LengthSquared())) throw new InvalidDataException("Invalid pose vector.");
        return value;
    }

    private static Quaternion ReadRotation(ref Cursor data)
    {
        var q = new Quaternion(ReadVector(ref data), data.F32());
        if (!float.IsFinite(q.LengthSquared()) || q.LengthSquared() < 1e-10f)
            throw new InvalidDataException("Invalid pose rotation.");
        return Quaternion.Normalize(q);
    }

    private static void RequireNode(ref Cursor schema, string kind, string name, int count)
    {
        if (schema.String() != kind || schema.String() != name || schema.Length32() != count)
            throw new InvalidDataException($"Invalid {name} layout.");
    }

    private static int ReadArrayCount(ref Cursor schema, int stride)
    {
        if (schema.String() != "LNode" || schema.Length32() != stride)
            throw new InvalidDataException("Invalid pose array type.");
        return schema.Length32();
    }

    private static int AlignedSize(int count, int stride) => count <= 1_000_000
        ? (count * stride + 15) & ~15 : throw new InvalidDataException("Excessive pose array size.");
}

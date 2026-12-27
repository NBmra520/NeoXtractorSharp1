using System.Numerics;
using NeoXtractor.Core.Mesh;

namespace NeoXtractor.Core.Animation;

public readonly record struct JointTransform(Vector3 Translation, Quaternion Rotation, Vector3 Scale)
{
    public static JointTransform Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public static JointTransform Interpolate(JointTransform first, JointTransform second, float amount)
    {
        if (!float.IsFinite(amount)) throw new ArgumentOutOfRangeException(nameof(amount));
        amount = Math.Clamp(amount, 0, 1);
        return new(Vector3.Lerp(first.Translation, second.Translation, amount),
            Quaternion.Normalize(Quaternion.Slerp(first.Rotation, second.Rotation, amount)),
            Vector3.Lerp(first.Scale, second.Scale, amount));
    }

    public Matrix4x4 ToMatrix()
    {
        if (!float.IsFinite(Rotation.LengthSquared()) || Rotation.LengthSquared() < 1e-12f ||
            !Finite(Translation) || !Finite(Scale))
            throw new InvalidDataException("Invalid joint transform.");
        return Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(Rotation)) *
            Matrix4x4.CreateTranslation(Translation);
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

public sealed class SkinningRig
{
    private readonly int[] _parents;
    private readonly int[] _order;
    private readonly Matrix4x4[] _inverseBind;

    public SkinningRig(IReadOnlyList<int> parents, IReadOnlyList<Matrix4x4> inverseBind)
    {
        if (parents.Count != inverseBind.Count || parents.Count == 0)
            throw new ArgumentException("The skeleton and inverse bind matrices must agree.");
        _parents = parents.ToArray();
        _inverseBind = inverseBind.ToArray();
        var children = Enumerable.Range(0, parents.Count).Select(_ => new List<int>()).ToArray();
        var queue = new Queue<int>();
        for (var i = 0; i < parents.Count; i++)
        {
            var parent = parents[i];
            if (parent == -1) queue.Enqueue(i);
            else if ((uint)parent >= (uint)parents.Count || parent == i)
                throw new InvalidDataException("Invalid joint parent.");
            else children[parent].Add(i);
        }
        var order = new List<int>(parents.Count);
        while (queue.TryDequeue(out var joint))
        {
            order.Add(joint);
            foreach (var child in children[joint]) queue.Enqueue(child);
        }
        if (order.Count != parents.Count) throw new InvalidDataException("Skeleton contains a cycle.");
        _order = order.ToArray();
        foreach (var matrix in _inverseBind)
            if (!float.IsFinite(matrix.GetDeterminant()) || !Matrix4x4.Invert(matrix, out _))
                throw new InvalidDataException("Invalid inverse bind matrix.");
    }

    public int JointCount => _parents.Length;

    /// <summary>Evaluates row-vector joint transforms, with inverse bind matrices supplied by the format reader.</summary>
    public void Evaluate(ReadOnlySpan<JointTransform> localPose, Span<Matrix4x4> world, Span<Matrix4x4> skin)
    {
        if (localPose.Length != JointCount || world.Length < JointCount || skin.Length < JointCount ||
            world.Overlaps(skin)) throw new ArgumentException("Invalid pose buffers.");
        foreach (var joint in _order)
        {
            var local = localPose[joint].ToMatrix();
            var parent = _parents[joint];
            world[joint] = parent < 0 ? local : local * world[parent];
            skin[joint] = _inverseBind[joint] * world[joint];
        }
    }

    public void Deform(MeshData mesh, ReadOnlySpan<Matrix4x4> skin, Span<Vector3> positions, Span<Vector3> normals)
    {
        if (skin.Length < JointCount || positions.Length < mesh.Mesh.Position.Count ||
            normals.Length < mesh.Mesh.Position.Count)
            throw new ArgumentException("Invalid deformation buffers.");
        var normalMatrices = new Matrix4x4[JointCount];
        for (var i = 0; i < JointCount; i++)
            normalMatrices[i] = Matrix4x4.Invert(skin[i], out var inverse) ? Matrix4x4.Transpose(inverse) : skin[i];
        for (var vertex = 0; vertex < mesh.Mesh.Position.Count; vertex++)
        {
            var source = ToVector(mesh.Mesh.Position[vertex]);
            var sourceNormal = vertex < mesh.Mesh.Normal.Count ? ToVector(mesh.Mesh.Normal[vertex]) : Vector3.Zero;
            var output = Vector3.Zero;
            var normal = Vector3.Zero;
            var total = 0f;
            if (vertex < mesh.Bones.Joints.Count && vertex < mesh.Bones.Weights.Count)
            {
                var joints = mesh.Bones.Joints[vertex];
                var weights = mesh.Bones.Weights[vertex];
                for (var influence = 0; influence < Math.Min(joints.Length, weights.Length); influence++)
                {
                    var joint = joints[influence];
                    var weight = (float)weights[influence];
                    if ((uint)joint >= (uint)JointCount || !float.IsFinite(weight) || weight <= 0) continue;
                    output += Vector3.Transform(source, skin[joint]) * weight;
                    normal += Vector3.TransformNormal(sourceNormal, normalMatrices[joint]) * weight;
                    total += weight;
                }
            }
            positions[vertex] = total > 0 ? output / total : source;
            if (total > 0) normal /= total;
            else normal = sourceNormal;
            normals[vertex] = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.Zero;
        }
    }

    private static Vector3 ToVector(double[] value) => value.Length >= 3
        ? new Vector3((float)value[0], (float)value[1], (float)value[2]) : Vector3.Zero;
}

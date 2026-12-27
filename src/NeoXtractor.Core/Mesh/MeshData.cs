using System.Globalization;

namespace NeoXtractor.Core.Mesh;

/// <summary>Contiguous vertex and face ranges for a source submesh.</summary>
public readonly record struct MeshPart(int FirstVertex, int VertexCount, int FirstFace, int FaceCount);

/// <summary>Represents the mesh part of a full mesh file (port of Mesh in mesh_loader/types.py).</summary>
public sealed class Mesh
{
    public int Vertexes { get; set; }

    public int Faces { get; set; }

    public List<double[]> Position { get; } = [];

    public List<double[]> Normal { get; } = [];

    public List<int[]> Face { get; } = [];

    public List<double[]> Uv { get; } = [];

    public List<MeshPart> Parts { get; } = [];

    /// <summary>Additional UV sets in the same per-vertex order as <see cref="Uv"/>.</summary>
    public List<List<double[]>> AdditionalUvLayers { get; } = [];
}

/// <summary>Represents the bone/skeleton part of a full mesh file (port of Bones).</summary>
public sealed class Bones
{
    public int HasBones { get; set; }

    public bool SkinWeightsAvailable { get; set; } = true;

    public List<int> Parents { get; } = [];

    public List<string> Names { get; } = [];

    public List<Matrix4> Matrix { get; } = [];

    public int Count { get; set; }

    public List<int[]> Joints { get; } = [];

    public List<double[]> Weights { get; } = [];
}

/// <summary>Standardized mesh data shared by every parser (port of MeshData).</summary>
public sealed class MeshData
{
    public int Version { get; init; }

    public int Type { get; init; }

    public Mesh Mesh { get; init; } = new();

    public Bones Bones { get; init; } = new();

    public int VertexCount => Mesh.Vertexes;

    public int FaceCount => Mesh.Faces;

    public int UvCount => Mesh.Uv.Count;

    public bool HasBones => Bones.HasBones is 1 or 4;

    public bool HasUvs => Mesh.Uv.Count == Mesh.Position.Count;

    /// <summary>Port of MeshData.validate().</summary>
    public bool Validate()
    {
        if (Mesh.Face.Count > 0)
        {
            var maxIndex = int.MinValue;
            foreach (var face in Mesh.Face)
            {
                foreach (var index in face)
                {
                    if (index < 0)
                    {
                        return false;
                    }

                    maxIndex = Math.Max(maxIndex, index);
                }
            }

            if (maxIndex >= Mesh.Vertexes)
            {
                return false;
            }
        }

        if (Bones.HasBones != 0)
        {
            if (Bones.Joints.Count != Mesh.Vertexes || Bones.Weights.Count != Mesh.Vertexes)
            {
                return false;
            }

            if (Bones.Joints.Count > 0)
            {
                var maxBoneIndex = int.MinValue;
                foreach (var joint in Bones.Joints)
                {
                    foreach (var index in joint)
                    {
                        maxBoneIndex = Math.Max(maxBoneIndex, index);
                    }
                }

                if (maxBoneIndex >= Bones.Names.Count)
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>
/// Row-major 4x4 double matrix. Python stores bone matrices as numpy arrays and
/// indexes them as <c>matrix[row, column]</c>; this type mirrors that.
/// </summary>
public readonly struct Matrix4
{
    private readonly double[] _values;

    public Matrix4(double[] values)
    {
        if (values.Length != 16)
        {
            throw new ArgumentException("A 4x4 matrix requires 16 values.", nameof(values));
        }

        _values = (double[])values.Clone();
    }

    public double this[int row, int column] => _values[row * 4 + column];

    public static Matrix4 Identity => new([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);

    /// <summary>Row-major copy, matching numpy <c>matrix.flatten()</c>.</summary>
    public double[] Flatten() => (double[])_values.Clone();

    /// <summary>Column-major copy, matching numpy <c>matrix.T.flatten()</c>.</summary>
    public double[] FlattenTransposed()
    {
        var result = new double[16];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                result[column * 4 + row] = _values[row * 4 + column];
            }
        }

        return result;
    }

    public Matrix4 Transpose()
    {
        var result = new double[16];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                result[row * 4 + column] = _values[column * 4 + row];
            }
        }

        return new Matrix4(result);
    }

    /// <summary>Matrix product, matching numpy <c>dot(a, b)</c>.</summary>
    public static Matrix4 Multiply(Matrix4 a, Matrix4 b)
    {
        var result = new double[16];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                double sum = 0;
                for (var k = 0; k < 4; k++)
                {
                    sum += a._values[row * 4 + k] * b._values[k * 4 + column];
                }

                result[row * 4 + column] = sum;
            }
        }

        return new Matrix4(result);
    }

    /// <summary>
    /// Gauss-Jordan inversion with partial pivoting. numpy uses LU with the same
    /// pivoting strategy, so affine translation matrices invert exactly.
    /// </summary>
    public Matrix4 Inverse()
    {
        var work = new double[4, 8];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                work[row, column] = _values[row * 4 + column];
            }

            work[row, 4 + row] = 1.0;
        }

        for (var column = 0; column < 4; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < 4; row++)
            {
                if (Math.Abs(work[row, column]) > Math.Abs(work[pivot, column]))
                {
                    pivot = row;
                }
            }

            if (work[pivot, column] == 0.0)
            {
                throw new InvalidOperationException("Singular matrix");
            }

            if (pivot != column)
            {
                for (var k = 0; k < 8; k++)
                {
                    (work[column, k], work[pivot, k]) = (work[pivot, k], work[column, k]);
                }
            }

            var divisor = work[column, column];
            for (var k = 0; k < 8; k++)
            {
                work[column, k] /= divisor;
            }

            for (var row = 0; row < 4; row++)
            {
                if (row == column)
                {
                    continue;
                }

                var factor = work[row, column];
                if (factor == 0.0)
                {
                    continue;
                }

                for (var k = 0; k < 8; k++)
                {
                    work[row, k] -= factor * work[column, k];
                }
            }
        }

        var result = new double[16];
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                result[row * 4 + column] = work[row, 4 + column];
            }
        }

        return new Matrix4(result);
    }

    public override string ToString() =>
        "[" + string.Join(", ", _values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]";
}

using System.Numerics;
using System.Text;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Mesh;

public static partial class NeoXMeshReader
{
    private readonly record struct Group(int Vertices, int Layers, int Colors);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static MeshData ReadFloatMesh(MeshBinaryReader reader, int version, bool skinned)
    {
        var wide = version == 4;
        var result = new MeshData
        {
            Version = version,
            Type = skinned && wide ? 2 : 1,
            Bones = skinned ? ReadSkeleton(reader, wide) : new Bones()
        };

        var limit = ReadMainBlockEnd(reader);
        var groups = new List<Group>();
        var (vertices, faces, layers) = ReadGroups(reader, limit, groups);
        var tagOffset = reader.Position + 24L * vertices;
        if (tagOffset + 2 > limit)
        {
            throw new InvalidDataException("Truncated float vertex streams.");
        }

        var start = reader.Position;
        reader.Position = (int)tagOffset;
        var tangents = version == 0 ? 0 : reader.ReadUInt16();
        var faceOffset = reader.Position + 12L * vertices * tangents;
        var attributes = groups.Sum(group => (8L * group.Layers + 4L * group.Colors) * group.Vertices);
        var skinBytes = skinned ? (wide ? 24L * vertices + 36 : 20L * vertices + 32) : 0;
        var end = faceOffset + 6L * faces + attributes + skinBytes;
        if (version == 4 && !skinned && layers == 8 && limit - end == attributes)
        {
            reader.Position = (int)end;
            while (reader.Position < limit && reader.ReadUInt8() == 0)
            {
                end++;
            }
        }

        if (tangents > 1 || end != limit)
        {
            throw new InvalidDataException("Unexpected float mesh stream sizes.");
        }

        var mesh = result.Mesh;
        mesh.Vertexes = vertices;
        mesh.Faces = faces;
        reader.Position = start;
        for (var i = 0; i < vertices; i++)
        {
            mesh.Position.Add([ReadFinite(reader), ReadFinite(reader), ReadFinite(reader)]);
        }

        for (var i = 0; i < vertices; i++)
        {
            var x = reader.ReadFloat();
            var y = reader.ReadFloat();
            var z = reader.ReadFloat();
            mesh.Normal.Add(float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) ? [x, y, z] : []);
        }

        reader.Position = (int)faceOffset;
        ReadFaces(reader, result);
        if (mesh.Normal.Exists(normal => normal.Length == 0))
        {
            RestoreMissingNormals(result);
        }

        for (var layer = 1; layer < layers; layer++)
        {
            mesh.AdditionalUvLayers.Add(new List<double[]>(vertices));
        }

        foreach (var group in groups)
        {
            for (var layer = 0; layer < layers; layer++)
            {
                var uv = layer == 0 ? mesh.Uv : mesh.AdditionalUvLayers[layer - 1];
                for (var i = 0; i < group.Vertices; i++)
                {
                    uv.Add(layer < group.Layers ? [ReadFinite(reader), ReadFinite(reader)] : [0, 0]);
                }
            }
        }

        if (skinned)
        {
            reader.Seek(groups.Sum(group => group.Vertices * group.Colors * 4), SeekOrigin.Current);
            ReadSkin(reader, result, wide);
        }

        return result;
    }

    private static void RestoreMissingNormals(MeshData result)
    {
        var mesh = result.Mesh;
        var sums = new Vector3[result.VertexCount];
        Vector3 Position(int index)
        {
            var p = mesh.Position[index];
            return new Vector3((float)p[0], (float)p[1], (float)p[2]);
        }

        foreach (var face in mesh.Face)
        {
            var a = Position(face[0]);
            var normal = Vector3.Cross(Position(face[1]) - a, Position(face[2]) - a);
            foreach (var index in face)
            {
                sums[index] += normal;
            }
        }

        for (var i = 0; i < sums.Length; i++)
        {
            if (mesh.Normal[i].Length != 0)
            {
                continue;
            }

            var length = sums[i].Length();
            var normal = length > 0 && float.IsFinite(length) ? sums[i] / length : Vector3.Zero;
            mesh.Normal[i] = [normal.X, normal.Y, normal.Z];
        }
    }

    private static Bones ReadSkeleton(MeshBinaryReader reader, bool wide, bool allowMissingRoot = false)
    {
        var count = reader.ReadUInt16();
        if (count is 0 or > 20000 || count * (wide ? 98 : 97) > reader.Length - reader.Position)
        {
            throw new InvalidDataException("Invalid skeleton size.");
        }

        var bones = new Bones { HasBones = 1, Count = count };
        for (var i = 0; i < count; i++)
        {
            var parent = ReadIndex(reader, wide);
            if (parent >= count)
            {
                throw new InvalidDataException("Invalid bone parent.");
            }

            bones.Parents.Add(parent);
        }

        for (var i = 0; i < count; i++)
        {
            var raw = reader.ReadBytes(32);
            var zero = Array.IndexOf(raw, (byte)0);
            var length = zero < 0 ? raw.Length : zero;
            string name;
            try
            {
                name = StrictUtf8.GetString(raw, 0, length);
            }
            catch (DecoderFallbackException)
            {
                var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                name = (gbk ?? throw new InvalidDataException("GBK is unavailable.")).GetString(raw, 0, length);
            }

            bones.Names.Add(name.Replace(' ', '_'));
        }

        if (reader.ReadUInt8() != 0)
        {
            reader.Seek(28 * count, SeekOrigin.Current);
        }

        for (var i = 0; i < count; i++)
        {
            var values = new double[16];
            for (var j = 0; j < values.Length; j++)
            {
                values[j] = reader.ReadFloat();
            }

            if (allowMissingRoot && i == 0 && values.All(double.IsNaN))
            {
                Log.Warning($"Mesh bone '{bones.Names[i]}' has no finite bind matrix. Using identity.");
                bones.Matrix.Add(Matrix4.Identity);
            }
            else if (values.All(double.IsFinite))
            {
                bones.Matrix.Add(new Matrix4(values));
            }
            else
            {
                throw new InvalidDataException("Non-finite bone matrix.");
            }
        }

        if (reader.ReadUInt8() != 0)
        {
            throw new InvalidDataException("Unexpected skeleton terminator.");
        }

        return bones;
    }

    private static int ReadIndex(MeshBinaryReader reader, bool wide)
    {
        var index = wide ? reader.ReadUInt16() : reader.ReadUInt8();
        return index == (wide ? ushort.MaxValue : byte.MaxValue) ? -1 : index;
    }

    private static void ReadSkin(MeshBinaryReader reader, MeshData result, bool wide)
    {
        var bones = result.Bones;
        for (var i = 0; i < result.VertexCount; i++)
        {
            bones.Joints.Add([ReadIndex(reader, wide), ReadIndex(reader, wide),
                ReadIndex(reader, wide), ReadIndex(reader, wide)]);
        }

        ReadWeights(reader, bones);
    }

    private static void ReadWeights(MeshBinaryReader reader, Bones bones)
    {
        foreach (var joints in bones.Joints)
        {
            var weights = new double[4];
            double total = 0;
            for (var i = 0; i < 4; i++)
            {
                var weight = reader.ReadFloat();
                if (joints[i] >= bones.Count)
                {
                    throw new InvalidDataException("Invalid skin joint.");
                }

                if (joints[i] < 0)
                {
                    joints[i] = 0;
                }
                else if (float.IsFinite(weight) && weight > 0)
                {
                    weights[i] = weight;
                    total += weight;
                }
            }

            // Some exported duplicate influences contain NaN. Preserve the remaining ratios.
            if (total > 0)
            {
                for (var i = 0; i < weights.Length; i++)
                {
                    weights[i] /= total;
                }
            }
            else
            {
                weights[0] = 1;
            }

            bones.Weights.Add(weights);
        }
    }
}

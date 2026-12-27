using System.Buffers.Binary;
using System.Text;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mesh;
using MeshGeometry = NeoXtractor.Core.Mesh.Mesh;

namespace NeoXtractor.Plugin.IdentityV.Mesh;

/// <summary>
/// Parser for the Identity V / NeoX v4 meshes whose vertex attributes are plain
/// floats. These meshes use a separate layout from the packed v4 geometry stream.
/// </summary>
internal sealed class Id5FloatMeshParser : IMeshParser
{
    private const uint MeshMagic = 0xBBC88034;
    private const int MaxVertexCount = 500000;
    private const int MaxFaceCount = 250000;
    private const int MaxBoneCount = 20000;

    private readonly record struct Submesh(uint VertexCount, uint FaceCount, byte UvLayers, byte ColorLength);

    private sealed class Header
    {
        public int HasBones;
        public int BoneCount;
        public List<int> Parents = [];
        public List<string> Names = [];
        public List<Matrix4> Matrices = [];
        public List<Submesh> Submeshes = [];
        public int VertexCount;
        public int FaceCount;
        public int DataStart;
        public int EndOffset;
    }

    public MeshData Parse(byte[] data)
    {
        var header = ReadHeader(data);
        var vertexCount = header.VertexCount;
        var faceCount = header.FaceCount;

        if (header.Submeshes.Sum(part => (long)part.VertexCount) != vertexCount ||
            header.Submeshes.Sum(part => (long)part.FaceCount) != faceCount)
            throw new InvalidDataException("Submesh totals do not match the geometry.");

        long uvTotal = 0;
        long colorTotal = 0;
        foreach (var submesh in header.Submeshes)
        {
            uvTotal += (long)submesh.UvLayers * submesh.VertexCount;
            colorTotal += (long)submesh.ColorLength * submesh.VertexCount;
        }

        // position float3, normal float3, u16 tag, optional tangent float3, faces, UV, color.
        var tangentOffset = (long)header.DataStart + 24L * vertexCount;
        if (tangentOffset + 2 > header.EndOffset)
            throw new InvalidDataException("Truncated tangent marker.");
        var tangents = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)tangentOffset, 2));
        if (tangents > 1) throw new InvalidDataException("Unsupported float mesh tangent marker.");
        var facesOffset = tangentOffset + 2 + 12L * vertexCount * tangents;
        var uvOffset = facesOffset + 6L * faceCount;
        var knownEnd = uvOffset + 8L * uvTotal + 4L * colorTotal;
        if (knownEnd > header.EndOffset || knownEnd > data.Length)
        {
            throw new InvalidDataException("v4 float section blocks overran the file");
        }

        var faces = new int[faceCount, 3];
        var faceStart = (int)facesOffset;
        for (var i = 0; i < faceCount * 3; i++)
        {
            var index = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(faceStart + i * 2, 2));
            if (index >= vertexCount)
            {
                throw new InvalidDataException("v4 float face index out of range");
            }

            faces[i / 3, i % 3] = index;
        }

        var positions = new double[vertexCount, 3];
        var normals = new double[vertexCount, 3];
        var normalTotal = 0.0;
        for (var i = 0; i < vertexCount * 3; i++)
        {
            var position = BinaryPrimitives.ReadSingleLittleEndian(
                data.AsSpan(header.DataStart + i * 4, 4));
            var normal = BinaryPrimitives.ReadSingleLittleEndian(
                data.AsSpan(header.DataStart + 12 * vertexCount + i * 4, 4));
            if (!float.IsFinite(position))
            {
                throw new InvalidDataException("v4 float position is not finite");
            }

            if (!float.IsFinite(normal))
            {
                normal = 0f;
            }

            positions[i / 3, i % 3] = position;
            normals[i / 3, i % 3] = normal;
            normalTotal += Math.Abs(normal);
        }

        if (normalTotal < 1e-6)
        {
            ComputeFaceNormals(positions, faces, normals, vertexCount, faceCount);
        }

        Log.Info(
            $"MESH: id5/v4-float | VERTS: {vertexCount} | FACES: {faceCount} | " +
            $"UV: {uvTotal} | TAIL: {header.EndOffset - knownEnd}");

        var mesh = new MeshGeometry { Vertexes = vertexCount, Faces = faceCount };
        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            mesh.Position.Add([positions[vertex, 0], positions[vertex, 1], positions[vertex, 2]]);
            mesh.Normal.Add([normals[vertex, 0], normals[vertex, 1], normals[vertex, 2]]);
        }

        for (var face = 0; face < faceCount; face++)
        {
            mesh.Face.Add([faces[face, 0], faces[face, 1], faces[face, 2]]);
        }

        var uvStart = (int)uvOffset;
        var firstVertex = 0;
        var firstFace = 0;
        var uvLayers = header.Submeshes.Max(part => part.UvLayers);
        // Extra layers are optional; do not allocate an unbounded number of
        // full-size placeholder arrays for sparse per-part streams.
        var extraLayers = Math.Clamp(uvLayers - 1, 0, 8);
        for (var layer = 0; layer < extraLayers; layer++)
            mesh.AdditionalUvLayers.Add([]);
        foreach (var part in header.Submeshes)
        {
            var partVertices = checked((int)part.VertexCount);
            var partFaces = checked((int)part.FaceCount);
            mesh.Parts.Add(new MeshPart(firstVertex, partVertices, firstFace, partFaces));
            for (var layer = 0; uvLayers > 0 && layer <= extraLayers; layer++)
            {
                var uv = layer == 0 ? mesh.Uv : mesh.AdditionalUvLayers[layer - 1];
                for (var vertex = 0; vertex < partVertices; vertex++)
                {
                    if (layer >= part.UvLayers)
                    {
                        uv.Add([0.0, 0.0]);
                        continue;
                    }
                    var offset = uvStart + (layer * partVertices + vertex) * 8;
                    var u = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset, 4));
                    var v = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset + 4, 4));
                    uv.Add([float.IsFinite(u) ? u : 0.0, float.IsFinite(v) ? v : 0.0]);
                }
            }
            uvStart += partVertices * part.UvLayers * 8;
            firstVertex += partVertices;
            firstFace += partFaces;
        }

        var bones = new Bones
        {
            HasBones = header.HasBones != 0 ? 1 : 0,
            Count = header.BoneCount,
        };
        bones.Parents.AddRange(header.Parents);
        bones.Names.AddRange(header.Names);
        bones.Matrix.AddRange(header.Matrices);
        var result = new MeshData { Version = 4, Type = 1, Mesh = mesh, Bones = bones };
        if (bones.HasBones != 0 && TryReadSkin(data, (int)knownEnd, header.EndOffset, result))
        {
            Log.Debug($"Decoded skin weights for {vertexCount} vertices.");
        }
        else
        {
            bones.SkinWeightsAvailable = false;
            if (bones.HasBones != 0)
                Log.Warning("Unrecognized float mesh skin layout; skeletal preview disabled.");
            for (var vertex = 0; vertex < vertexCount; vertex++)
            {
                bones.Joints.Add([0, 0, 0, 0]);
                bones.Weights.Add([1.0, 0.0, 0.0, 0.0]);
            }
        }
        return result;
    }

    private static bool TryReadSkin(byte[] data, int offset, int end, MeshData result)
    {
        var bones = result.Bones;
        foreach (var wide in new[] { true, false })
        {
            if (!wide && bones.Count > byte.MaxValue) continue;
            var footer = offset + (wide ? 24L : 20L) * result.VertexCount;
            if (footer + 4 > end) continue;
            var bitCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)footer, 4));
            if (bitCount < bones.Count || bitCount > MaxBoneCount) continue;
            var afterMask = (int)footer + 4 + (int)((bitCount + 7) / 8);
            if (afterMask > end || (afterMask < end &&
                !HasExtraGeometry(data.AsSpan(afterMask, end - afterMask)))) continue;

            var reader = new MeshBinaryReader(data) { Position = offset };
            try
            {
                NeoXMeshReader.ReadSkin(reader, result, wide);
                if (reader.Position == footer) return true;
            }
            catch (InvalidDataException ex)
            {
                Log.Debug($"Float mesh skin stream rejected: {ex.Message}");
            }
            bones.Joints.Clear();
            bones.Weights.Clear();
        }

        return false;
    }

    private static bool HasExtraGeometry(ReadOnlySpan<byte> tail)
    {
        // Some scene props append a second indexed geometry stream after the bone mask.
        if (tail.Length < 12) return false;
        var vertices = BinaryPrimitives.ReadInt32LittleEndian(tail);
        if (vertices is <= 0 or > MaxVertexCount || 12L + vertices * 12L > tail.Length) return false;
        tail = tail[(4 + vertices * 12)..];
        var indices = BinaryPrimitives.ReadInt32LittleEndian(tail);
        if (indices is <= 0 or > MaxFaceCount * 3 || indices % 3 != 0 || 8L + indices * 2L > tail.Length)
            return false;
        for (var i = 0; i < indices; i++)
            if (BinaryPrimitives.ReadUInt16LittleEndian(tail[(4 + i * 2)..]) >= vertices) return false;
        tail = tail[(4 + indices * 2)..];
        if (BinaryPrimitives.ReadInt32LittleEndian(tail) != vertices || 4 + vertices * 4 > tail.Length)
            return false;
        var padding = tail[(4 + vertices * 4)..];
        return padding.Length < 16 && !padding.ContainsAnyExcept((byte)0);
    }

    /// <summary>
    /// Walks the standard NeoX v4 header: 16-bit bone parents (when detected),
    /// the absolute geometry end offset, the submesh offset table and the totals.
    /// </summary>
    private static Header ReadHeader(byte[] data)
    {
        if (data.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)) != MeshMagic)
        {
            throw new InvalidDataException("not a NeoX mesh file");
        }

        var f = new MeshBinaryReader(data);
        _ = f.ReadUInt32(); // magic
        var version = f.ReadUInt16();
        _ = f.ReadUInt16(); // always 0x0500
        var hasBones = f.ReadUInt16();
        _ = f.ReadUInt16(); // always 0x0000
        if (version != 4)
        {
            throw new InvalidDataException($"unsupported mesh version {version}");
        }

        var header = new Header { HasBones = hasBones };
        if (hasBones is 1 or 4)
        {
            var boneCount = f.ReadUInt16();
            if (boneCount == 0 || boneCount > MaxBoneCount)
            {
                throw new InvalidDataException($"implausible bone count {boneCount}");
            }

            header.BoneCount = boneCount;
            var parents16 = BonesIs16(f, boneCount);
            var unused = parents16 ? 0xFFFF : 0xFF;
            for (var i = 0; i < boneCount; i++)
            {
                var parent = parents16 ? f.ReadUInt16() : f.ReadUInt8();
                header.Parents.Add(parent == unused ? -1 : parent);
            }

            for (var i = 0; i < boneCount; i++)
            {
                var raw = f.ReadBytes(32);
                var terminator = Array.IndexOf(raw, (byte)0);
                var name = Encoding.UTF8.GetString(raw, 0, terminator < 0 ? 32 : terminator);
                header.Names.Add(name.Replace(" ", "_"));
            }

            var boneExtraInfo = f.ReadUInt8();
            if (boneExtraInfo != 0)
            {
                f.Seek(28 * boneCount, SeekOrigin.Current);
            }

            for (var i = 0; i < boneCount; i++)
            {
                var values = new double[16];
                for (var k = 0; k < 16; k++)
                {
                    values[k] = f.ReadFloat();
                }

                header.Matrices.Add(new Matrix4(values));
            }

            var flag1 = f.ReadUInt8();
            if (flag1 != 0)
            {
                throw new InvalidDataException($"unexpected flag after bone block: {flag1}");
            }
        }

        var ending = (int)f.ReadUInt32();
        if (ending <= f.Position || ending > data.Length)
        {
            throw new InvalidDataException($"implausible geometry end offset {ending}");
        }

        header.EndOffset = ending;
        f.Seek(ending, SeekOrigin.Begin);
        var meshesInside = f.ReadUInt16();
        if (meshesInside == 0 || meshesInside > 64)
        {
            throw new InvalidDataException($"implausible submesh count {meshesInside}");
        }

        var mainOffset = (int)f.ReadUInt32();
        for (var i = 1; i < meshesInside; i++)
        {
            _ = f.ReadUInt32();
        }

        if (mainOffset < 0 || mainOffset + 12 > data.Length)
        {
            throw new InvalidDataException($"implausible submesh table offset {mainOffset}");
        }

        f.Seek(mainOffset, SeekOrigin.Begin);

        uint totalVertices = 0;
        uint totalFaces = 0;
        for (var guard = 0; guard < 4096; guard++)
        {
            if (f.Position + 12 > data.Length)
            {
                throw new InvalidDataException("submesh table overran the file");
            }

            var vertices = f.ReadUInt32();
            var faceCount = f.ReadUInt32();
            var uvLayers = f.ReadUInt8();
            var colorLength = f.ReadUInt8();
            var mustBeOne = f.ReadUInt16();
            header.Submeshes.Add(new Submesh(vertices, faceCount, uvLayers, colorLength));

            if (mustBeOne == 1)
            {
                var secondGroup = f.Position;
                var repeatedVertices = f.ReadUInt32();
                var repeatedFaces = f.ReadUInt32();
                var remaining = ending - f.Position;
                var plausible = repeatedVertices > 0 && repeatedFaces > 0 &&
                                repeatedVertices <= MaxVertexCount && repeatedFaces <= MaxFaceCount &&
                                (long)repeatedVertices * 12 + (long)repeatedFaces * 6 <= remaining;
                if (plausible)
                {
                    totalVertices = repeatedVertices;
                    totalFaces = repeatedFaces;
                }
                else
                {
                    f.Seek(secondGroup, SeekOrigin.Begin);
                    totalVertices = vertices;
                    totalFaces = faceCount;
                }

                break;
            }

            f.Seek(-2, SeekOrigin.Current);
        }

        if (totalVertices == 0 || totalVertices > MaxVertexCount ||
            totalFaces == 0 || totalFaces > MaxFaceCount)
        {
            throw new InvalidDataException("implausible vertex/face totals");
        }

        header.VertexCount = (int)totalVertices;
        header.FaceCount = (int)totalFaces;
        header.DataStart = f.Position;
        return header;
    }

    /// <summary>Same heuristic as MeshParser0's bones_is_16(), with EOF guards.</summary>
    private static bool BonesIs16(MeshBinaryReader f, int bones)
    {
        var start = f.Position;
        f.Seek(bones, SeekOrigin.Current);
        var count = 0;
        while (f.PeekOrZero() != 0 && count <= 64)
        {
            count++;
        }

        if (count == 0 || count > 32)
        {
            f.Seek(start, SeekOrigin.Begin);
            return true;
        }

        while (f.PeekOrZero() == 0 && count <= 4096)
        {
            count++;
        }

        f.Seek(start, SeekOrigin.Begin);
        return count != 31;
    }

    private static void ComputeFaceNormals(
        double[,] positions,
        int[,] faces,
        double[,] normals,
        int vertexCount,
        int faceCount)
    {
        for (var face = 0; face < faceCount; face++)
        {
            var i0 = faces[face, 0];
            var i1 = faces[face, 1];
            var i2 = faces[face, 2];
            double ax = positions[i1, 0] - positions[i0, 0];
            double ay = positions[i1, 1] - positions[i0, 1];
            double az = positions[i1, 2] - positions[i0, 2];
            double bx = positions[i2, 0] - positions[i0, 0];
            double by = positions[i2, 1] - positions[i0, 1];
            double bz = positions[i2, 2] - positions[i0, 2];
            var nx = ay * bz - az * by;
            var ny = az * bx - ax * bz;
            var nz = ax * by - ay * bx;
            for (var k = 0; k < 3; k++)
            {
                var index = faces[face, k];
                normals[index, 0] += nx;
                normals[index, 1] += ny;
                normals[index, 2] += nz;
            }
        }

        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            var length = Math.Sqrt(
                normals[vertex, 0] * normals[vertex, 0] +
                normals[vertex, 1] * normals[vertex, 1] +
                normals[vertex, 2] * normals[vertex, 2]);
            if (length == 0)
            {
                length = 1.0;
            }

            normals[vertex, 0] /= length;
            normals[vertex, 1] /= length;
            normals[vertex, 2] /= length;
        }
    }
}

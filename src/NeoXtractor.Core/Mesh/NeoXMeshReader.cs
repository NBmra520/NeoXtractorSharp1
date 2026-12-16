namespace NeoXtractor.Core.Mesh;

/// <summary>Reads layout 5 geometry after the signature, version, layout and kind.</summary>
public static partial class NeoXMeshReader
{
    public static MeshData ReadChannelMesh(MeshBinaryReader reader, int version, bool skinned)
    {
        var bones = skinned ? ReadSkeleton(reader, true, allowMissingRoot: version == 6) : new Bones();
        var limit = ReadMainBlockEnd(reader);
        var (vertices, faces, uvLayers) = ReadGroups(reader, limit);
        if (limit - reader.Position < 69 || reader.ReadUInt8() != 0)
        {
            throw new InvalidDataException("Unsupported mesh vertex encoding.");
        }

        var scaleX = ReadFinite(reader);
        var scaleY = ReadFinite(reader);
        var scaleZ = ReadFinite(reader);
        reader.Seek(13 * sizeof(float), SeekOrigin.Current);

        var channels = ReadChannels(reader, vertices, faces, uvLayers, limit, skinned, version);
        var result = new MeshData { Version = version, Type = skinned ? 4 : 3, Bones = bones };
        var mesh = result.Mesh;
        mesh.Vertexes = vertices;
        mesh.Faces = faces;

        reader.Position = channels[0].Offset;
        for (var i = 0; i < vertices; i++)
        {
            mesh.Position.Add(channels[0].Format == 0
                ? [ReadFinite(reader), ReadFinite(reader), ReadFinite(reader)]
                : [ReadSigned(reader) * scaleX, ReadSigned(reader) * scaleY, ReadSigned(reader) * scaleZ]);
        }

        reader.Position = channels[1].Offset;
        for (var i = 0; i < vertices; i++)
        {
            mesh.Normal.Add([ReadSigned(reader), ReadSigned(reader), ReadSigned(reader)]);
        }

        reader.Position = channels[3].Offset;
        ReadFaces(reader, result);

        if (skinned)
        {
            reader.Position = channels[6].Offset;
            for (var i = 0; i < vertices; i++)
            {
                bones.Joints.Add([ReadIndex(reader, true), ReadIndex(reader, true),
                    ReadIndex(reader, true), ReadIndex(reader, true)]);
            }

            reader.Position = channels[5].Offset;
            ReadWeights(reader, bones);
        }

        for (var layer = 0; layer < uvLayers; layer++)
        {
            var channel = channels[8 + layer];
            reader.Position = channel.Offset;
            var uv = layer == 0 ? mesh.Uv : new List<double[]>(vertices);
            for (var i = 0; i < vertices; i++)
            {
                if (channel.Format == 4)
                {
                    uv.Add([reader.ReadUInt16() / 65535.0, reader.ReadUInt16() / 65535.0]);
                }
                else
                {
                    uv.Add([ReadFinite(reader), ReadFinite(reader)]);
                }
            }

            if (layer > 0)
            {
                mesh.AdditionalUvLayers.Add(uv);
            }
        }

        return result;
    }

    private static void ReadFaces(MeshBinaryReader reader, MeshData result)
    {
        var mesh = result.Mesh;
        var vertices = result.VertexCount;
        var faces = result.FaceCount;
        for (var i = 0; i < faces; i++)
        {
            var a = reader.ReadUInt16();
            var b = reader.ReadUInt16();
            var c = reader.ReadUInt16();
            if (a >= vertices || b >= vertices || c >= vertices)
            {
                throw new InvalidDataException($"Triangle {i} references a missing vertex.");
            }

            mesh.Face.Add([a, b, c]);
        }
    }

    private static int ReadMainBlockEnd(MeshBinaryReader reader)
    {
        var directory = reader.ReadUInt32();
        var headerEnd = reader.Position;
        if (directory < reader.Position || directory > reader.Length - 6)
        {
            throw new InvalidDataException("Invalid mesh directory offset.");
        }

        reader.Position = (int)directory;
        var count = reader.ReadUInt16();
        if (count == 0 || count * 4 > reader.Length - reader.Position)
        {
            throw new InvalidDataException("Invalid mesh block count.");
        }

        var start = reader.ReadUInt32();
        var end = count > 1 ? reader.ReadUInt32() : directory;
        if (start < headerEnd || start >= end || end > directory)
        {
            throw new InvalidDataException("Invalid main mesh block range.");
        }

        reader.Position = (int)start;
        return (int)end;
    }

    private static (int Vertices, int Faces, int UvLayers) ReadGroups(
        MeshBinaryReader reader, int limit, List<Group>? groups = null)
    {
        long vertices = 0;
        long faces = 0;
        var uvLayers = 0;
        while (true)
        {
            if (limit - reader.Position < 10 + 2 + 8 || groups?.Count >= 65536)
            {
                throw new InvalidDataException("Invalid mesh group table.");
            }

            var count = reader.ReadUInt32();
            vertices += count;
            faces += reader.ReadUInt32();
            var layers = reader.ReadUInt8();
            var colors = reader.ReadUInt8();
            uvLayers = Math.Max(uvLayers, layers);
            groups?.Add(new Group(checked((int)count), layers, colors));
            if (reader.ReadUInt16() == 1)
            {
                break;
            }

            reader.Seek(-2, SeekOrigin.Current);
        }

        if (vertices is < 1 or > 65536 || faces is < 1 or > 250000 || uvLayers > 8 ||
            reader.ReadUInt32() != vertices || reader.ReadUInt32() != faces)
        {
            throw new InvalidDataException("Invalid mesh group totals.");
        }

        return ((int)vertices, (int)faces, uvLayers);
    }

    private readonly record struct Channel(int Offset, byte Format);

    private static Channel[] ReadChannels(MeshBinaryReader reader, int vertices, int faces, int uvLayers,
        int limit, bool skinned, int version)
    {
        var count = checked((int)reader.ReadUInt32());
        var required = (skinned ? 7 : 4) + uvLayers;
        var tangents = count == required + 1;
        if ((!tangents && (count != required || version == 7)) || limit - reader.Position < count * 12)
        {
            throw new InvalidDataException("Invalid mesh channel table.");
        }

        var channels = new Channel[8 + uvLayers];
        var bufferStart = reader.Position + count * 12;
        var length = limit - bufferStart;
        long previousEnd = 0;
        for (var i = 0; i < count; i++)
        {
            var expected = !tangents && i >= 2 ? i + 1 : i;
            if (!skinned && expected >= 5)
            {
                expected += 3;
            }

            var id = reader.ReadUInt8();
            var format = reader.ReadUInt8();
            var width = reader.ReadUInt8();
            var normalized = reader.ReadUInt8();
            var elements = reader.ReadUInt32();
            var offset = reader.ReadUInt32();
            var stride = (id, format, width, normalized) switch
            {
                (0, 0, 3, 0) when skinned => 12,
                (0 or 1, 5, 3, 1) => 6,
                (5, 0, 4, 0) => 16,
                (6, 4, 4, 0) => 8,
                (7, 6, 1, 0) => 1,
                (2, 5, 4, 1) => 8,
                (3, 4, 1, 0) => 2,
                (4, 6, 4, 0) => 4,
                (>= 8, 4, 2, 1) => 4,
                (>= 8, 0, 2, 0) => 8,
                _ => throw new InvalidDataException($"Unsupported mesh channel {id} format.")
            };

            var end = offset + (long)elements * stride;
            if (id != expected || (id != 7 && elements != (id == 3 ? faces * 3 : vertices)) ||
                offset < previousEnd || end > length)
            {
                throw new InvalidDataException($"Invalid mesh channel {id} bounds or count.");
            }

            channels[id] = new Channel(bufferStart + (int)offset, format);
            previousEnd = end;
        }

        return channels;
    }

    private static double ReadSigned(MeshBinaryReader reader) => Math.Max(-1.0, reader.ReadInt16() / 32767.0);

    private static float ReadFinite(MeshBinaryReader reader)
    {
        var value = reader.ReadFloat();
        return float.IsFinite(value) ? value : throw new InvalidDataException("Non-finite mesh attribute.");
    }
}

using NeoXtractor.Core.Mesh;

namespace NeoXtractor.Plugin.InflaNew.Mesh;

internal sealed class InflaMeshParser : IMeshParser
{
    public MeshData Parse(byte[] data)
    {
        var reader = new MeshBinaryReader(data);
        if (reader.ReadUInt32() != 0xBBC88034)
        {
            throw new InvalidDataException("Invalid NeoX mesh signature.");
        }

        var version = reader.ReadUInt16();
        var layout = reader.ReadUInt16();
        var kind = reader.ReadUInt32();
        if (layout == 5 && version is 2 or 3 or 4 && kind is 0 or 1)
        {
            return NeoXMeshReader.ReadFloatMesh(reader, version, kind == 1);
        }

        if (layout != 5 || version != 7 || kind != 3)
        {
            throw new InvalidDataException("Unsupported Infinite Lagrange mesh layout.");
        }

        return NeoXMeshReader.ReadChannelMesh(reader, version, false);
    }
}

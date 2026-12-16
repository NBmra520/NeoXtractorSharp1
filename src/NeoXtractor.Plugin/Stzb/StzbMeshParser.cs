using NeoXtractor.Core.Mesh;

namespace NeoXtractor.Plugin.Stzb;

internal sealed class StzbMeshParser : IMeshParser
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
        return (layout, version, kind) switch
        {
            (5, 6, 3 or 4) => NeoXMeshReader.ReadChannelMesh(reader, version, kind == 4),
            (5, 0 or 2 or 3 or 4, 0) => NeoXMeshReader.ReadFloatMesh(reader, version, false),
            _ => throw new InvalidDataException("Unsupported STZB mesh layout.")
        };
    }
}

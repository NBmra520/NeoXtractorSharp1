using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Core.Mesh;

public sealed record GimScene(MeshData Mesh, ImageData?[] FaceTextures, int ModelCount,
    int Parts, int TexturedParts, IReadOnlyList<string> Diagnostics, byte AlphaCutoff = 0);

public interface IGimPreviewProvider
{
    IReadOnlyList<int> Variants(string path);
    GimScene Load(IArchiveReader archive, string path, byte[] descriptor, int? variant,
        Func<byte[], string, ImageData> decodeTexture, CancellationToken cancellationToken);
}

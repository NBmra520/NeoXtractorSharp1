using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;

namespace NeoXtractor.Core.Mesh;

public sealed record GimScene(MeshData Mesh, ImageData?[] FaceTextures, int ModelCount,
    int Parts, int TexturedParts, IReadOnlyList<string> Diagnostics, byte AlphaCutoff = 0, string? SkeletonPath = null);

public enum SceneModelLayer { Model, Roof, Backdrop, Helper }

public interface IGimPreviewProvider
{
    SceneModelLayer ClassifySceneModel(string path) => SceneModelLayer.Model;
    IReadOnlyList<int> Variants(string path);
    IReadOnlyList<string> FindModelsForSkeleton(IArchiveReader archive, string skeletonPath, CancellationToken token) => [];
    GimScene Load(IArchiveReader archive, string path, byte[] descriptor, int? variant,
        Func<byte[], string, ImageData> decodeTexture, CancellationToken cancellationToken);
}

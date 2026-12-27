using System.Numerics;
using System.Security.Cryptography;
using System.Xml;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Mesh;

namespace NeoXtractor.Gui.Viewers;

// Packed in the software renderer's coordinate system, ready to install on the UI thread.
internal sealed record SceneGeometry(float[] Positions, Vector2[] Uv, int[] Triangles, ImageData?[] Textures,
    byte[] Cutoffs, int Loaded, int Hidden, int Missing, int Limited, int Textured, bool TextureLimit, string? FirstError)
{
    private const int MaxVertices = 2_000_000;
    private const int MaxTriangles = 1_500_000;
    private const int MaxTextureBytes = 192 * 1024 * 1024;

    internal static SceneGeometry Build(IArchiveReader archive, IGimPreviewProvider provider,
        IEnumerable<SceneChunk> chunks, SceneModelLayer layer, IProgress<string> progress, CancellationToken token)
    {
        var positions = new List<float>();
        var uv = new List<Vector2>();
        var triangles = new List<int>();
        var textures = new List<ImageData?>();
        var cutoffs = new List<byte>();
        var instances = chunks.SelectMany(chunk => chunk.Instances).ToArray();
        var visible = instances.Where(item => layer == SceneModelLayer.Helper ||
            (!item.Hidden && provider.ClassifySceneModel(item.Model) <= layer)).ToArray();
        var hidden = instances.Length - visible.Length;
        var useLow = visible.Length > 750;
        var groups = visible.GroupBy(item => (item.Model, item.LowModel)).ToArray();
        var loaded = 0;
        var missing = 0;
        var limited = 0;
        var textured = 0;
        long textureBytes = 0;
        var textureCache = new Dictionary<(string, string), ImageData>();
        var textureLimit = false;
        string? error = null;

        for (var i = 0; i < groups.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var group = groups[i];
            if (i % 10 == 0) progress.Report($"Loading scene models {i + 1:N0} / {groups.Length:N0}");
            if (uv.Count >= MaxVertices || textures.Count >= MaxTriangles)
            {
                limited += group.Count();
                continue;
            }
            var (model, low) = group.Key;
            var primary = useLow ? low ?? model : model;
            var fallback = useLow ? model : low;
            var scene = Load(primary);
            if (scene is null && fallback is not null && primary != fallback) scene = Load(fallback);
            if (scene is null)
            {
                missing += group.Count();
                error ??= model;
                continue;
            }

            var mesh = scene.Mesh.Mesh;
            foreach (var instance in group)
            {
                token.ThrowIfCancellationRequested();
                if (mesh.Position.Count > MaxVertices - uv.Count || mesh.Face.Count > MaxTriangles - textures.Count)
                {
                    limited++;
                    continue;
                }

                var start = uv.Count;
                var transform = instance.Transform;
                var mirrored = transform.GetDeterminant() < 0;
                for (var j = 0; j < mesh.Position.Count; j++)
                {
                    var p = mesh.Position[j];
                    var v = Vector3.Transform(new Vector3((float)p[0], (float)p[1], (float)p[2]), transform);
                    if (!float.IsFinite(v.LengthSquared())) break;
                    positions.Add(-v.X);
                    positions.Add(v.Y);
                    positions.Add(v.Z);
                    var tex = j < mesh.Uv.Count ? mesh.Uv[j] : null;
                    uv.Add(tex is [var u, var w, ..] && double.IsFinite(u) && double.IsFinite(w)
                        ? new Vector2((float)u, (float)w) : Vector2.Zero);
                }
                if (uv.Count != start + mesh.Position.Count)
                {
                    positions.RemoveRange(start * 3, positions.Count - start * 3);
                    uv.RemoveRange(start, uv.Count - start);
                    missing++;
                    continue;
                }

                for (var j = 0; j < mesh.Face.Count; j++)
                {
                    var face = mesh.Face[j];
                    triangles.Add(start + face[mirrored ? 0 : 1]);
                    triangles.Add(start + face[mirrored ? 1 : 0]);
                    triangles.Add(start + face[2]);
                    textures.Add(scene.FaceTextures[j]);
                    cutoffs.Add(scene.AlphaCutoff);
                }
                loaded++;
                if (scene.TexturedParts > 0) textured++;
            }
        }
        token.ThrowIfCancellationRequested();
        return new SceneGeometry([.. positions], [.. uv], [.. triangles], [.. textures], [.. cutoffs],
            loaded, hidden, missing, limited, textured, textureLimit, error);

        // Different GIMs can reference the same texture. Share pixels only within this load.
        ImageData DecodeTexture(byte[] data, string extension)
        {
            token.ThrowIfCancellationRequested();
            var key = (extension, Convert.ToHexString(SHA256.HashData(data)));
            if (textureCache.TryGetValue(key, out var image)) return image;
            if (!textureLimit)
            {
                image = TextureViewer.ConvertEntry(data, extension);
                textureBytes += image.Rgba.Length;
                if (textureBytes <= MaxTextureBytes)
                {
                    textureCache.Add(key, image);
                    return image;
                }
                textureLimit = true;
            }
            throw new InvalidDataException("Scene texture memory limit reached.");
        }

        GimScene? Load(string path)
        {
            try
            {
                var data = archive.ReadResource(path, token);
                if (data is null) return null;
                var result = provider.Load(archive, path, data, null, DecodeTexture, token);
                var mesh = result.Mesh.Mesh;
                if (mesh.Face.Count == 0 || mesh.Face.Count != result.FaceTextures.Length ||
                    mesh.Position.Any(p => p.Length < 3) ||
                    mesh.Face.Any(face => face.Length != 3 || (uint)face[0] >= mesh.Position.Count ||
                        (uint)face[1] >= mesh.Position.Count || (uint)face[2] >= mesh.Position.Count)) return null;
                return result;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or
                                       ArgumentException or OverflowException or InvalidOperationException or NotSupportedException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
    }
}

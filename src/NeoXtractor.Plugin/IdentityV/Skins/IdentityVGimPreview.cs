using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Plugin.IdentityV.Mesh;

namespace NeoXtractor.Plugin.IdentityV.Skins;

internal sealed class IdentityVGimPreview : IGimPreviewProvider
{
    private static string Canonical(string path)
    {
        path = path.Replace('\\', '/').TrimStart('/');
        if (path.StartsWith("chr_player/", StringComparison.Ordinal)) return "chr/player/" + path[11..];
        if (path.StartsWith("chr_boss/", StringComparison.Ordinal)) return "chr/boss/" + path[9..];
        if (path.StartsWith("dm65_", StringComparison.Ordinal))
        {
            var player = "chr/player/" + path;
            var boss = "chr/boss/" + path;
            return IdentityVSkinRecipes.TryGet(boss, out _) ? boss : player;
        }
        return path;
    }

    public IReadOnlyList<int> Variants(string path) => IdentityVSkinRecipes.Variants(Canonical(path));

    // These are display hints only. The full scene still includes every layer.
    public SceneModelLayer ClassifySceneModel(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name.Contains("pengzhuang") || name.Contains("_collision") || name.Contains("_bloom") ||
            name.Contains("_fog0")) return SceneModelLayer.Helper;
        if (name.Contains("_skybox") || name.Contains("_sky0") || name.Contains("_far0") ||
            name.Contains("_yuanshan") || name.Contains("_mountain") || name.Contains("_moon0") ||
            name.Contains("_cloud0") || name.Contains("_water0")) return SceneModelLayer.Backdrop;
        if (name.Contains("_ceiling") || name.Contains("_roof") || name.Contains("_tianhuaban"))
            return SceneModelLayer.Roof;
        return SceneModelLayer.Model;
    }

    public IReadOnlyList<string> FindModelsForSkeleton(IArchiveReader archive, string skeletonPath, CancellationToken token)
    {
        var skeleton = IdentityVSkinResources.Normalize(Canonical(skeletonPath));
        if (skeleton is null || !skeleton.Contains('/')) return [];
        var directory = skeleton[..(skeleton.LastIndexOf('/') + 1)];
        var candidates = new List<(string Path, ArchiveEntryHandle Handle)>();
        foreach (var handle in archive.EnumerateEntries())
        {
            token.ThrowIfCancellationRequested();
            var filename = handle.Info.Filename;
            if (!filename.EndsWith(".gim", StringComparison.OrdinalIgnoreCase)) continue;
            var path = Canonical(filename);
            if (path.StartsWith(directory, StringComparison.Ordinal)) candidates.Add((path, handle));
        }
        var result = new List<string>();
        foreach (var candidate in candidates.OrderBy(c => c.Path.Count(ch => ch == '/')).ThenBy(c => c.Path, StringComparer.Ordinal).Take(256))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var entry = candidate.Handle.Decode();
                if (entry.GetLoadError() is not null) continue;
                var root = IdentityVSkinResources.Parse(entry.Data);
                if (Skeleton(candidate.Path, root) == skeleton) result.Add(candidate.Path);
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException or ArgumentException or InvalidOperationException)
            {
                NeoXtractor.Core.Infrastructure.Log.Debug($"Cannot inspect model {candidate.Path}: {ex.Message}");
            }
            if (result.Count >= 64) break;
        }
        return result;
    }

    private static string? Skeleton(string modelPath, XElement root)
    {
        var reference = (string?)root.Element("SkeletonFile")?.Element("FileName")?.Attribute("Value");
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var path = reference.Replace('\\', '/');
        if (path.StartsWith('/') || path.StartsWith("chr/", StringComparison.Ordinal) ||
            path.StartsWith("chr_player/", StringComparison.Ordinal) || path.StartsWith("chr_boss/", StringComparison.Ordinal))
            return IdentityVSkinResources.Normalize(path);
        return IdentityVSkinResources.Normalize(modelPath[..(modelPath.LastIndexOf('/') + 1)] + path);
    }

    public GimScene Load(IArchiveReader archive, string path, byte[] descriptor, int? variant,
        Func<byte[], string, ImageData> decodeTexture, CancellationToken cancellationToken)
    {
        path = Canonical(path);
        IdentityVSkinRecipe? recipe = null;
        if (variant is int id)
        {
            if (!IdentityVSkinRecipes.TryGetByClothId(id, out var cloth) || cloth?.GimPath != path)
                throw new InvalidDataException("The selected variant does not use this GIM.");
            recipe = cloth.Recipe;
        }
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [path] = descriptor };
        var plan = IdentityVSkinResources.ResolveCore(archive, path, recipe, cancellationToken, payloads);
        var diagnostics = plan.Missing.ToList();
        var root = IdentityVSkinResources.Parse(descriptor);
        var textures = new Dictionary<string, ImageData?>(StringComparer.Ordinal);
        var loader = new MeshLoader(new Id5FloatMeshParser());
        var merged = new MeshData();
        var faceTextures = new List<ImageData?>();
        var modelCount = 0;
        var parts = 0;
        var textured = 0;
        MeshData? body = null;
        foreach (var model in plan.Models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (model.Mesh is not { } meshPath || loader.LoadFromBytes(payloads[meshPath]) is not { } data)
            {
                if (body is null)
                    throw new InvalidDataException(model.Mesh is null
                        ? $"Mesh not found: {plan.Missing.FirstOrDefault() ?? model.Gim}. Check the IDX, WPK files and name tables."
                        : $"Unsupported mesh: {model.Mesh} ({payloads[model.Mesh].Length} bytes).");
                diagnostics.Add($"Unavailable attachment: {model.Gim}");
                continue;
            }
            var attachmentBone = -1;
            if (model.Socket is { } socket)
            {
                var node = root.Element("SocketObject")?.Elements().FirstOrDefault(x => (string?)x.Attribute("Name") == socket);
                if (body is null || node is null || !PlaceAttachment(body.Bones, data, node))
                {
                    diagnostics.Add($"Unverified attachment placement: {socket}");
                    continue;
                }
                attachmentBone = BindingBone(body.Bones, node);
            }
            var isBody = body is null;
            body ??= data;
            if (isBody)
            {
                var bones = merged.Bones;
                bones.HasBones = data.Bones.HasBones;
                bones.SkinWeightsAvailable = data.Bones.SkinWeightsAvailable;
                bones.Count = data.Bones.Count;
                bones.Names.AddRange(data.Bones.Names);
                bones.Parents.AddRange(data.Bones.Parents);
                bones.Matrix.AddRange(data.Bones.Matrix);
            }
            Append(data, model, isBody, attachmentBone);
        }
        // A scene-wide cutoff is safe only when the entire model uses a single material.
        var cutoff = plan.Models is [{ Submeshes: [var single] }] ? single.AlphaCutoff : (byte)0;
        return new GimScene(merged, [.. faceTextures], modelCount, parts, textured, diagnostics, cutoff, Skeleton(path, root));

        void Append(MeshData data, IdentityVModelResources model, bool isBody, int attachmentBone)
        {
            var name = model.Gim;
            var mesh = data.Mesh;
            var destination = merged.Mesh;
            var first = destination.Position.Count;
            // A single declared material group covers the whole mesh when the reader
            // supplies no ranges. Never infer boundaries between multiple groups.
            IReadOnlyList<MeshPart> groups = mesh.Parts;
            if (groups.Count == 0 && mesh.Face.Count > 0 && data.HasUvs &&
                model.Submeshes is [{ Submesh: "Sub0" }])
                groups = [new MeshPart(0, mesh.Position.Count, 0, mesh.Face.Count)];
            var faces = new ImageData?[mesh.Face.Count];
            var rangesValid = groups.Count > 0 && groups[0].FirstFace == 0 &&
                groups[^1].FirstFace + groups[^1].FaceCount == faces.Length &&
                groups.All(p => p.FirstFace >= 0 && p.FaceCount >= 0 && p.FirstFace <= faces.Length - p.FaceCount);
            if (rangesValid)
            {
                for (var i = 0; i < groups.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = "Sub" + i.ToString(CultureInfo.InvariantCulture);
                    if (model.Submeshes.FirstOrDefault(x => x.Submesh == key)?.Texture is not { } uri || !data.HasUvs)
                        continue;
                    if (!textures.TryGetValue(uri, out var image))
                    {
                        try
                        {
                            image = decodeTexture(payloads[uri], Path.GetExtension(uri).TrimStart('.'));
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                            or NotSupportedException or InvalidOperationException or OverflowException)
                        {
                            diagnostics.Add($"Cannot decode {uri}: {ex.Message}");
                        }
                        textures[uri] = image;
                    }
                    if (image is null) continue;
                    Array.Fill(faces, image, groups[i].FirstFace, groups[i].FaceCount);
                    textured++;
                }
                parts += groups.Count;
            }
            else
            {
                diagnostics.Add($"Submesh ranges unavailable; geometry only: {name}");
                parts += Math.Max(1, groups.Count);
            }

            // A malformed vertex must not poison camera bounds or connect two merged models.
            if (mesh.Position.Any(v => !Finite(v)) ||
                mesh.Face.Any(face => face.Length != 3 || face.Any(k => (uint)k >= (uint)mesh.Position.Count)))
            {
                var indices = new Dictionary<int, int>();
                var skipped = 0;
                for (var i = 0; i < mesh.Face.Count; i++)
                {
                    var face = mesh.Face[i];
                    if (face.Length != 3 || face.Any(k => (uint)k >= (uint)mesh.Position.Count || !Finite(mesh.Position[k])))
                    {
                        skipped++;
                        continue;
                    }
                    var mapped = new int[3];
                    for (var corner = 0; corner < 3; corner++)
                    {
                        var k = face[corner];
                        if (!indices.TryGetValue(k, out var index))
                        {
                            indices[k] = index = destination.Position.Count;
                            destination.Position.Add(mesh.Position[k]);
                            AddBinding(k);
                            destination.Normal.Add(k < mesh.Normal.Count ? mesh.Normal[k] : new double[3]);
                            destination.Uv.Add(k < mesh.Uv.Count ? mesh.Uv[k] : new double[2]);
                        }
                        mapped[corner] = index;
                    }
                    destination.Face.Add(mapped);
                    faceTextures.Add(faces[i]);
                }
                if (indices.Count == 0) throw new InvalidDataException($"No valid triangles: {name}");
                diagnostics.Add($"Filtered invalid geometry ({skipped} triangles): {name}");
            }
            else
            {
                destination.Position.AddRange(mesh.Position);
                for (var k = 0; k < mesh.Position.Count; k++) AddBinding(k);
                destination.Normal.AddRange(mesh.Normal.Count == mesh.Position.Count ? mesh.Normal :
                    Enumerable.Range(0, mesh.Position.Count).Select(_ => new double[3]));
                destination.Uv.AddRange(data.HasUvs ? mesh.Uv :
                    Enumerable.Range(0, mesh.Position.Count).Select(_ => new double[2]));
                foreach (var face in mesh.Face) destination.Face.Add(face.Select(i => checked(i + first)).ToArray());
                faceTextures.AddRange(faces);
            }
            destination.Vertexes = destination.Position.Count;
            destination.Faces = destination.Face.Count;
            modelCount++;

            void AddBinding(int vertex)
            {
                if (isBody && vertex < data.Bones.Joints.Count && vertex < data.Bones.Weights.Count)
                {
                    merged.Bones.Joints.Add(data.Bones.Joints[vertex]);
                    merged.Bones.Weights.Add(data.Bones.Weights[vertex]);
                }
                else if (attachmentBone >= 0)
                {
                    merged.Bones.Joints.Add([attachmentBone]);
                    merged.Bones.Weights.Add([1.0]);
                }
                else
                {
                    merged.Bones.Joints.Add([]);
                    merged.Bones.Weights.Add([]);
                }
            }

            static bool Finite(double[] v) => v.Length >= 3 && double.IsFinite(v[0]) &&
                double.IsFinite(v[1]) && double.IsFinite(v[2]);
        }
    }

    private static int BindingBone(Bones bones, XElement socket)
    {
        var name = (string?)socket.Attribute("BindingBone") ?? "";
        var index = bones.Names.IndexOf(name);
        if (index < 0)
        {
            name = name.Replace(' ', '_');
            index = bones.Names.IndexOf(name);
        }
        return index >= 0 && index == bones.Names.LastIndexOf(name) ? index : -1;
    }

    private static bool PlaceAttachment(Bones parent, MeshData attachment, XElement socket)
    {
        var child = attachment.Bones;
        if (child.Matrix.Count == 0 || child.Matrix.Count != child.Parents.Count) return false;
        var bone = BindingBone(parent, socket);
        if (bone < 0 || bone >= parent.Matrix.Count) return false;
        var position = ((string?)socket.Attribute("LocalPosition") ?? "")
            .Trim('(', ')', '[', ']').Split(',', StringSplitOptions.TrimEntries);
        if (position.Length != 3 ||
            !float.TryParse(position[0], CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(position[1], CultureInfo.InvariantCulture, out var y) ||
            !float.TryParse(position[2], CultureInfo.InvariantCulture, out var z)) return false;
        var m = parent.Matrix[bone];
        var expected = new Vector3(
            (float)(x * m[0, 0] + y * m[1, 0] + z * m[2, 0] + m[3, 0]),
            (float)(x * m[0, 1] + y * m[1, 1] + z * m[2, 1] + m[3, 1]),
            (float)(x * m[0, 2] + y * m[1, 2] + z * m[2, 2] + m[3, 2]));
        for (var i = 0; i < child.Matrix.Count; i++)
        {
            if (child.Parents[i] >= 0 && child.Parents[i] < child.Matrix.Count) continue;
            var c = child.Matrix[i];
            var origin = new Vector3((float)c[3, 0], (float)c[3, 1], (float)c[3, 2]);
            if (Vector3.Distance(expected, origin) < 0.02f) return true;

            // A root at (0,0,0) with the parent's orientation is authored in socket space.
            // Other pieces (e.g. ribbons) already include the bind translation.
            if (!float.IsFinite(expected.LengthSquared())) continue;
            var aligned = true;
            for (var row = 0; row < 3; row++)
                for (var column = 0; column < 3; column++)
                    aligned &= Math.Abs(c[row, column] - m[row, column]) < 0.0001;
            // Both 7 and 263 use a local TRS. A local origin is sufficient even if
            // the child has its own bind rotation. World-space parts still require alignment.
            if (origin.LengthSquared() < 0.000001f && (string?)socket.Attribute("BindType") is "7" or "263")
            {
                var basis = new Matrix4x4(
                    (float)m[0,0], (float)m[0,1], (float)m[0,2], 0,
                    (float)m[1,0], (float)m[1,1], (float)m[1,2], 0,
                    (float)m[2,0], (float)m[2,1], (float)m[2,2], 0,
                    expected.X, expected.Y, expected.Z, 1);
                return TransformLocal(attachment, socket, basis);
            }
            if (!aligned) continue;
            var translation = new Vector3((float)m[3,0], (float)m[3,1], (float)m[3,2]);
            if (Vector3.Distance(origin, translation) > 0.0002f) continue;
            var delta = expected - origin;
            foreach (var vertex in attachment.Mesh.Position)
            {
                vertex[0] += delta.X;
                vertex[1] += delta.Y;
                vertex[2] += delta.Z;
            }
            return true;
        }
        return false;
    }

    private static bool TransformLocal(MeshData attachment, XElement socket, Matrix4x4 parent)
    {
        Span<float> r = stackalloc float[4];
        Span<float> s = stackalloc float[3];
        if (!ReadValues("LocalRotation", r) || !ReadValues("LocalScale", s)) return false;
        var q = new Quaternion(r[0], r[1], r[2], r[3]);
        if (Math.Abs(q.LengthSquared() - 1f) > 0.01f) return false;
        var transform = Matrix4x4.CreateScale(s[0], s[1], s[2])
            * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q)) * parent;
        if (!Matrix4x4.Invert(transform, out var inverse)) return false;
        var normals = Matrix4x4.Transpose(inverse);
        foreach (var v in attachment.Mesh.Position)
        {
            var point = Vector3.Transform(new Vector3((float)v[0], (float)v[1], (float)v[2]), transform);
            (v[0], v[1], v[2]) = (point.X, point.Y, point.Z);
        }
        foreach (var n in attachment.Mesh.Normal)
        {
            var normal = Vector3.TransformNormal(new Vector3((float)n[0], (float)n[1], (float)n[2]), normals);
            if (normal.LengthSquared() > 0) normal = Vector3.Normalize(normal);
            (n[0], n[1], n[2]) = (normal.X, normal.Y, normal.Z);
        }
        return true;

        bool ReadValues(string name, Span<float> values)
        {
            var parts = ((string?)socket.Attribute(name) ?? "").Trim('(', ')', '[', ']').Split(',');
            if (parts.Length != values.Length) return false;
            for (var i = 0; i < values.Length; i++)
                if (!float.TryParse(parts[i], CultureInfo.InvariantCulture, out values[i]) ||
                    !float.IsFinite(values[i])) return false;
            return true;
        }
    }
}

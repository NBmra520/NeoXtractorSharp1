using System.Numerics;
using NeoXtractor.Core.Mesh;

namespace NeoXtractor.Core.Animation;

public sealed class MeshMotionPlayer
{
    private readonly MeshData _mesh;
    private readonly NativeMotion _motion;
    private readonly SkinningRig _rig;
    private readonly JointTransform[] _rest;
    private readonly JointMotion?[] _tracks;
    private readonly JointTransform[] _pose;
    private readonly Matrix4x4[] _world;
    private readonly Matrix4x4[] _skin;
    private readonly int _rootJoint;

    public MeshMotionPlayer(MeshData mesh, NativeMotion motion)
    {
        _mesh = mesh;
        _motion = motion;
        var bones = mesh.Bones;
        var count = bones.Names.Count;
        if (!bones.SkinWeightsAvailable)
            throw new InvalidDataException("Model skin weights are not decoded; skeletal preview is unavailable.");
        if (count == 0 || count != bones.Matrix.Count || count != bones.Parents.Count ||
            bones.Joints.Count != mesh.Mesh.Position.Count || bones.Weights.Count != mesh.Mesh.Position.Count)
            throw new InvalidDataException("Model does not have a complete skin binding.");
        var globals = new Matrix4x4[count];
        var inverses = new Matrix4x4[count];
        _rest = new JointTransform[count];
        _tracks = new JointMotion?[count];
        _pose = new JointTransform[count];
        _world = new Matrix4x4[count];
        _skin = new Matrix4x4[count];
        for (var i = 0; i < count; i++)
        {
            var m = bones.Matrix[i];
            globals[i] = new Matrix4x4(
                (float)m[0,0], (float)m[0,1], (float)m[0,2], (float)m[0,3],
                (float)m[1,0], (float)m[1,1], (float)m[1,2], (float)m[1,3],
                (float)m[2,0], (float)m[2,1], (float)m[2,2], (float)m[2,3],
                (float)m[3,0], (float)m[3,1], (float)m[3,2], (float)m[3,3]);
            if (!Matrix4x4.Invert(globals[i], out inverses[i]))
                throw new InvalidDataException("Model contains a singular bind transform.");
        }
        _rig = new SkinningRig(bones.Parents, inverses);
        var roots = Enumerable.Range(0, count).Where(i => bones.Parents[i] == -1).ToArray();
        _rootJoint = roots.Length == 1 ? roots[0] : -1;
        var trackNames = motion.Tracks.GroupBy(t => Normalize(t.Name), StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var modelNames = bones.Names.GroupBy(Normalize, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var parent = bones.Parents[i];
            var local = parent == -1 ? globals[i] : globals[i] * inverses[parent];
            if (!Matrix4x4.Decompose(local, out var scale, out var rotation, out var translation))
                throw new InvalidDataException("Model contains an unsupported bind transform.");
            _rest[i] = new(translation, rotation, scale);
            var key = Normalize(bones.Names[i]);
            if (modelNames.Contains(key) && trackNames.TryGetValue(key, out var track))
            {
                _tracks[i] = track;
                MatchedJoints++;
            }
        }
        if (MatchedJoints == 0) throw new InvalidDataException("No compatible animation joints found.");
        IsStaticPose = _tracks.All(track => track is null ||
            (track.Translation.Count <= 1 && track.Rotation.Count <= 1 && track.Scale.Count <= 1));
        Positions = new Vector3[mesh.Mesh.Position.Count];
        Normals = new Vector3[Positions.Length];
    }

    public int MatchedJoints { get; }
    public bool IsStaticPose { get; }
    public int JointCount => _rest.Length;
    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }
    public Vector3? RootPosition => _rootJoint >= 0 ? _world[_rootJoint].Translation : null;

    public void Sample(double seconds)
    {
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        var frame = Math.Clamp(seconds, 0, _motion.Duration) * _motion.FramesPerSecond;
        for (var i = 0; i < _rest.Length; i++)
            _pose[i] = _tracks[i]?.Sample(frame, _rest[i]) ?? _rest[i];
        _rig.Evaluate(_pose, _world, _skin);
        _rig.Deform(_mesh, _skin, Positions, Normals);
    }

    private static string Normalize(string name) => name.Replace(' ', '_');
}

using System.Numerics;

namespace NeoXtractor.Gui.Viewers;

internal sealed class MeshCamera
{
    private const float HalfFov = MathF.PI / 8f;
    private static readonly float Slope = MathF.Tan(HalfFov);

    private Vector3 _center;
    private float _radius = 1f;
    private float _distance = 3f;
    private Vector2 _pan;
    private float _yaw;
    private float _pitch;

    public bool Perspective { get; private set; } = true;

    public void Frame(Vector3 center, float radius)
    {
        _center = center;
        _radius = radius > 0 && float.IsFinite(radius) ? radius : 1f;
        Focus();
    }

    public void TranslateTarget(Vector3 offset) => _center += offset;

    public void Focus()
    {
        _pan = Vector2.Zero;
        _distance = 1.08f * _radius / MathF.Sin(HalfFov);
    }

    public void Reset()
    {
        _yaw = _pitch = 0;
        Perspective = true;
        Focus();
    }

    public void SetOrthogonal(float yaw, float pitch)
    {
        _yaw = yaw;
        _pitch = pitch;
        Perspective = false;
    }

    public void Orbit(float dx, float dy, float viewport)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

        Perspective = true;
        var radians = MathF.PI / MathF.Max(360f, viewport);
        _yaw = MathF.IEEERemainder(_yaw + dx * radians, MathF.Tau);
        _pitch = Math.Clamp(_pitch + dy * radians, -MathF.PI / 2, MathF.PI / 2);
    }

    public void Pan(float dx, float dy, float viewport)
    {
        _pan += new Vector2(dx, -dy) * (2 * _distance * Slope / viewport);
    }

    // The anchor is measured from the viewport center, in units of its shorter side, Y up.
    public void Zoom(float factor, Vector2 anchor)
    {
        var next = Math.Clamp(_distance * factor, _radius * 0.01f, _radius * 100f);
        _pan += anchor * (2 * Slope * (next - _distance));
        _distance = next;
    }

    public Matrix4x4 BuildMvp(int width, int height, out Matrix4x4 rotation)
    {
        // With row vectors, yaw must precede pitch so vertical drags use screen X.
        rotation = Matrix4x4.CreateRotationY(_yaw) * Matrix4x4.CreateRotationX(_pitch);
        var depth = Perspective ? _distance : MathF.Max(_distance, 2 * _radius);
        var view = Matrix4x4.CreateTranslation(-_center) * rotation
                   * Matrix4x4.CreateTranslation(new Vector3(_pan, -depth));
        var near = MathF.Max(_radius * 0.0001f, depth - 1.1f * _radius);
        var far = depth + 2 * _radius;
        var scale = 2 * Slope * (Perspective ? near : _distance) / Math.Max(1, Math.Min(width, height));
        var w = Math.Max(1, width) * scale;
        var h = Math.Max(1, height) * scale;
        var projection = Perspective
            ? Matrix4x4.CreatePerspective(w, h, near, far)
            : Matrix4x4.CreateOrthographic(w, h, near, far);
        return view * projection;
    }
}

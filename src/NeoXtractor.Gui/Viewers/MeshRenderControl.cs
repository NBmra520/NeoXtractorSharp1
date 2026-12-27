using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Gui.Theme;

namespace NeoXtractor.Gui.Viewers;

/// <summary>
/// Software rasterizer for the mesh viewer. Ports the QRhi renderer from
/// <c>gui/renderers/mesh_renderer.py</c> and the camera from
/// <c>gui/widgets/viewers/mesh_viewer/camera.py</c>: solid shaded triangles with a
/// depth buffer, a ground grid, and the same orbit / pan / dolly / WASD controls.
/// </summary>
public sealed class MeshRenderControl : Control
{
    private const float SprintMultiplier = 2f;
    private const int MaxRenderWidth = 1920;
    private const int TargetBands = 64;

    private static readonly Color BackgroundColor = Color.FromRgb(59, 59, 59);
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(BackgroundColor);
    private const int BackgroundPixel = unchecked((int)0xFF3B3B3B);
    private static readonly byte GridShade = 76;
    private static readonly float GridHalfSize = 360f;
    private static readonly int GridSteps = 10;

    private MeshData? _mesh;
    private ImageData?[]? _faceTextures;
    private ImageData?[]? _triangleTextures;
    private Vector2[] _uv = [];
    private int[] _visibleSourceTriangle = [];

    // Flattened geometry, rebuilt whenever a mesh is loaded.
    private float[] _positions = [];
    private float[] _normals = [];
    private bool _hasVertexNormals;
    private int[] _triangles = [];
    private int[] _edges = [];
    private bool _edgesDirty;
    // One normalised shading normal per triangle, computed once at load time so the
    // per-frame path only needs a dot product against the view matrix.
    private float[] _triNormals = [];

    // Per-frame scratch buffers.
    private float[] _screenX = [];
    private float[] _screenY = [];
    private float[] _screenZ = [];
    private bool[] _valid = [];

    // Visible triangles of the current frame, filled by PrepareTriangles.
    private int[] _visibleIndex = [];
    private float[] _visibleShade = [];
    private int[] _visibleMinY = [];
    private int[] _visibleMaxY = [];
    private int _visibleCount;

    // Per-frame edge spans for the wireframe pass.
    private float[] _lineCoords = [];
    private int[] _lineMinY = [];
    private int[] _lineMaxY = [];

    // Screen bands used to spread rasterisation across cores.
    private int[] _bandStart = [];
    private int[] _bandCursor = [];
    private int[] _bandItems = [];
    private int _bandCount;
    private int _bandHeight;

    private readonly MeshCamera _camera = new();
    private long _lastFrame;
    private float Viewport => MathF.Max(1f, (float)Math.Min(Bounds.Width, Bounds.Height));

    // Hardware path. Null when the platform has no GL context to give us.
    private readonly MeshGlSurface? _glSurface;
    private readonly MeshOverlay _overlay;
    private bool _glGeometryDirty = true;
    private readonly bool _gpuRequested;

    private WriteableBitmap? _bitmap;
    private int[] _pixels32 = [];
    private float[] _depth = [];
    private int _pixelWidth;
    private int _pixelHeight;

    private readonly HashSet<Key> _heldKeys = [];
    private DispatcherTimer? _frameTimer;
    private DragMode _dragMode;
    private Point _lastPointer;

    private enum DragMode
    {
        None,
        Orbit,
        Pan,
    }

    public MeshRenderControl() : this(true) { }

    internal MeshRenderControl(bool allowGpu)
    {
        Focusable = true;
        ClipToBounds = true;

        var preference = Environment.GetEnvironmentVariable("NEOXT_MESH_GPU");
        _gpuRequested = allowGpu && !string.Equals(preference, "0", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(preference, "off", StringComparison.OrdinalIgnoreCase);

        _overlay = new MeshOverlay(this) { IsHitTestVisible = false };
        if (_gpuRequested)
        {
            _glSurface = new MeshGlSurface { IsHitTestVisible = false };
            VisualChildren.Add(_glSurface);
        }

        VisualChildren.Add(_overlay);

        if (_glSurface is not null)
        {
            _glSurface.MsaaSamples = ReadMsaaPreference();
            // Repaint when the context arrives or is lost: before it is ready the
            // software rasterizer owns the viewport, afterwards the GL surface does.
            _glSurface.StateChanged += () =>
            {
                _glSurface.IsVisible = _glSurface.Ready;
                InvalidateVisual();
            };
        }
    }

    /// <summary>
    /// Sample count requested in the settings window. The GL surface clamps it to
    /// what the driver supports and falls back to no MSAA rather than failing.
    /// </summary>
    internal static int ReadMsaaPreference()
    {
        try
        {
            var settings = (Application.Current as App)?.SettingsManager;
            return settings?.Get("graphics.msaa", 4) ?? 4;
        }
        catch (Exception)
        {
            return 4;
        }
    }

    // The control hosts the GL surface plus a text overlay, but stays a plain Control
    // so Render() can still draw the software framebuffer when GL is unavailable.
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in VisualChildren)
        {
            if (child is Layoutable layoutable)
            {
                layoutable.Measure(availableSize);
            }
        }

        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in VisualChildren)
        {
            if (child is Layoutable layoutable)
            {
                layoutable.Arrange(new Rect(finalSize));
            }
        }

        return finalSize;
    }

    /// <summary>True while the GL surface owns the viewport.</summary>
    private bool UseGpu => _gpuRequested && _glSurface is { Ready: true, Failed: false };

    /// <summary>Renders the text that floats above the 3D view (and the empty state).</summary>
    private sealed class MeshOverlay(MeshRenderControl owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawOverlayContent(context);
    }

    /// <summary>MSAA sample count for the hardware path; 0 disables it.</summary>
    public int MsaaSamples
    {
        get => _glSurface?.MsaaSamples ?? 0;
        set
        {
            if (_glSurface is not null)
            {
                _glSurface.MsaaSamples = value;
            }
        }
    }

    public bool Wireframe { get; set; }

    public bool DrawBones { get; set; } = true;

    public bool DrawNormals { get; set; }

    public bool DrawText { get; set; } = true;

    public void LoadMesh(MeshData? mesh) => LoadMesh(mesh, null);

    private byte _alphaCutoff;
    private byte[]? _sceneCutoffs;
    private float _minHeight, _maxHeight;
    private float _ceiling = float.PositiveInfinity;
    private bool _hasDeformedGeometry;

    internal void LoadMesh(MeshData? mesh, ImageData?[]? faceTextures, byte alphaCutoff = 0)
    {
        if (mesh is null)
        {
            UnloadMesh();
            return;
        }
        _mesh = mesh;
        _hasDeformedGeometry = false;
        _faceTextures = faceTextures;
        _alphaCutoff = alphaCutoff;
        _sceneCutoffs = null;
        _ceiling = float.PositiveInfinity;
        BuildGeometry();
        _overlay.InvalidateVisual();
        InvalidateVisual();
    }

    internal void LoadScene(SceneGeometry scene)
    {
        UnloadMesh();
        _positions = scene.Positions;
        _triangles = scene.Triangles;
        _uv = scene.Uv;
        _triangleTextures = scene.Textures;
        _sceneCutoffs = scene.Cutoffs;
        _hasVertexNormals = false;
        FinishGeometry(scene.Uv.Length);
        FrameCurrentPose();
        SetSceneView(top: false);
    }

    internal void SetSceneView(bool top)
    {
        _camera.Focus();
        _camera.SetOrthogonal(top ? 0 : -MathF.PI / 5, top ? MathF.PI / 2 : MathF.PI / 5);
        InvalidateVisual();
    }

    internal void SetSceneCeiling(float fraction)
    {
        _ceiling = fraction >= 1 ? float.PositiveInfinity : float.Lerp(_minHeight, _maxHeight, fraction);
        InvalidateVisual();
    }

    internal void SetDeformedGeometry(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Vector3> normals)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_mesh is null || positions.Length != _positions.Length / 3 ||
            (_hasVertexNormals && normals.Length != positions.Length))
            throw new ArgumentException("Pose does not match the loaded mesh.");
        for (var i = 0; i < positions.Length; i++)
        {
            var point = positions[i];
            _positions[i * 3] = -point.X;
            _positions[i * 3 + 1] = point.Y;
            _positions[i * 3 + 2] = point.Z;
            if (!_hasVertexNormals) continue;
            var normal = normals[i];
            _normals[i * 3] = -normal.X;
            _normals[i * 3 + 1] = normal.Y;
            _normals[i * 3 + 2] = normal.Z;
        }
        _hasDeformedGeometry = true;
        BuildTriangleNormals();
        _glGeometryDirty = true;
        InvalidateVisual();
    }

    public void UnloadMesh()
    {
        _mesh = null;
        _hasDeformedGeometry = false;
        _faceTextures = null;
        _sceneCutoffs = null;
        _ceiling = float.PositiveInfinity;
        _triangleTextures = null;
        _uv = [];
        _visibleSourceTriangle = [];
        _positions = [];
        _normals = [];
        _triangles = [];
        _triNormals = [];
        _edges = [];
        _edgesDirty = true;
        _screenX = [];
        _screenY = [];
        _screenZ = [];
        _valid = [];
        _visibleIndex = [];
        _visibleShade = [];
        _visibleMinY = [];
        _visibleMaxY = [];
        _visibleCount = 0;
        _lineCoords = [];
        _lineMinY = [];
        _lineMaxY = [];
        _glGeometryDirty = true;
        _overlay.InvalidateVisual();
        InvalidateVisual();
    }

    /// <summary>Restores the initial camera orientation and frames the whole mesh.</summary>
    public void ResetView()
    {
        if (_sceneCutoffs is not null) SetSceneView(top: false);
        else if (_hasDeformedGeometry) FrameCurrentPose();
        else _camera.Reset();
        InvalidateVisual();
    }

    internal void FollowRootDelta(Vector3 delta)
    {
        if (float.IsFinite(delta.X) && float.IsFinite(delta.Z))
            _camera.TranslateTarget(new Vector3(-delta.X, 0f, delta.Z));
    }

    internal void FrameCurrentPose(float? orthographicYaw = null)
    {
        if (_positions.Length == 0) return;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < _positions.Length; i += 3)
        {
            var p = new Vector3(_positions[i], _positions[i + 1], _positions[i + 2]);
            if (!float.IsFinite(p.LengthSquared())) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        var center = (min + max) * 0.5f;
        _minHeight = min.Y;
        _maxHeight = max.Y;
        if (!float.IsFinite(center.LengthSquared())) return;
        var radiusSquared = 0f;
        for (var i = 0; i < _positions.Length; i += 3)
        {
            var p = new Vector3(_positions[i], _positions[i + 1], _positions[i + 2]);
            if (float.IsFinite(p.LengthSquared()))
                radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(p, center));
        }
        _camera.Frame(center, MathF.Sqrt(radiusSquared));
        if (orthographicYaw is float yaw) _camera.SetOrthogonal(yaw, 0f);
        else _camera.Reset();
        InvalidateVisual();
    }

    private void BuildGeometry()
    {
        if (_mesh is null)
        {
            return;
        }

        var positions = _mesh.Mesh.Position;
        var count = positions.Count;
        _positions = new float[count * 3];
        var minX = float.MaxValue;
        var minY = float.MaxValue;
        var minZ = float.MaxValue;
        var maxX = float.MinValue;
        var maxY = float.MinValue;
        var maxZ = float.MinValue;
        for (var i = 0; i < count; i++)
        {
            var p = positions[i];
            // The Python renderer flips X so the model faces the same way.
            var x = p.Length > 0 ? -(float)p[0] : 0f;
            var y = p.Length > 1 ? (float)p[1] : 0f;
            var z = p.Length > 2 ? (float)p[2] : 0f;
            _positions[i * 3] = x;
            _positions[i * 3 + 1] = y;
            _positions[i * 3 + 2] = z;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }

        var center = count > 0
            ? new Vector3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f)
            : Vector3.Zero;
        var radiusSquared = 0f;
        for (var i = 0; i < _positions.Length; i += 3)
        {
            var vertex = new Vector3(_positions[i], _positions[i + 1], _positions[i + 2]);
            radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(vertex, center));
        }

        _camera.Frame(center, MathF.Sqrt(radiusSquared));

        var normals = _mesh.Mesh.Normal;
        _hasVertexNormals = normals.Count == count && count > 0;
        _normals = _hasVertexNormals ? new float[count * 3] : [];
        if (_hasVertexNormals)
        {
            for (var i = 0; i < count; i++)
            {
                var n = normals[i];
                _normals[i * 3] = n.Length > 0 ? -(float)n[0] : 0f;
                _normals[i * 3 + 1] = n.Length > 1 ? (float)n[1] : 0f;
                _normals[i * 3 + 2] = n.Length > 2 ? (float)n[2] : 0f;
            }
        }

        var faces = _mesh.Mesh.Face;
        var faceCount = faces.Count;
        var triCount = 0;
        for (var i = 0; i < faceCount; i++)
        {
            var length = faces[i].Length;
            if (length >= 3)
            {
                triCount += length - 2;
            }
        }

        var triangles = new int[triCount * 3];
        _uv = [];
        _triangleTextures = null;
        if (_faceTextures?.Length == faceCount && _mesh.HasUvs)
        {
            _triangleTextures = new ImageData?[triCount];
            _uv = _mesh.Mesh.Uv.Select(uv => uv.Length >= 2 &&
                double.IsFinite(uv[0]) && double.IsFinite(uv[1])
                ? new Vector2((float)uv[0], (float)uv[1]) : Vector2.Zero).ToArray();
        }
        var cursor = 0;
        var maxIndex = 0;
        for (var i = 0; i < faceCount; i++)
        {
            var face = faces[i];
            if (face.Length < 3)
            {
                continue;
            }
            // Fan triangulation, matching the untriangulated faces in the Python port.
            var a = face[0];
            for (var j = 1; j + 1 < face.Length; j++)
            {
                var b = face[j];
                var c = face[j + 1];
                if ((uint)a >= (uint)count || (uint)b >= (uint)count || (uint)c >= (uint)count)
                {
                    continue;
                }
                // Preserve the face's source material even when a polygon fans out.
                if (_triangleTextures is not null)
                    _triangleTextures[cursor / 3] = _faceTextures![i];
                // Swap the first two indices like ProcessedMeshData does.
                triangles[cursor++] = b;
                triangles[cursor++] = a;
                triangles[cursor++] = c;
                if (b > maxIndex) maxIndex = b;
                if (a > maxIndex) maxIndex = a;
                if (c > maxIndex) maxIndex = c;
            }
        }

        _triangles = cursor == triangles.Length ? triangles : triangles[..cursor];
        FinishGeometry(count);
    }

    private void FinishGeometry(int count)
    {
        BuildTriangleNormals();
        _edges = [];
        _edgesDirty = true;
        _visibleIndex = [];
        _visibleShade = [];
        _visibleMinY = [];
        _visibleMaxY = [];
        _visibleCount = 0;
        _lineCoords = [];
        _lineMinY = [];
        _lineMaxY = [];
        _screenX = new float[count];
        _screenY = new float[count];
        _screenZ = new float[count];
        _valid = new bool[count];
        _glGeometryDirty = true;
    }

    /// <summary>
    /// Pre-computes one unit normal per triangle. The renderer only needs the Z component
    /// of the rotated normal, and a pure rotation preserves length, so a per-frame dot
    /// product replaces a full transform plus square root.
    /// </summary>
    private void BuildTriangleNormals()
    {
        var triangles = _triangles;
        var triCount = triangles.Length / 3;
        if (_triNormals.Length != triCount * 3) _triNormals = new float[triCount * 3];
        for (var t = 0; t < triCount; t++)
        {
            var ia = triangles[t * 3];
            var ib = triangles[t * 3 + 1];
            var ic = triangles[t * 3 + 2];
            float nx, ny, nz;
            if (_hasVertexNormals)
            {
                nx = _normals[ia * 3] + _normals[ib * 3] + _normals[ic * 3];
                ny = _normals[ia * 3 + 1] + _normals[ib * 3 + 1] + _normals[ic * 3 + 1];
                nz = _normals[ia * 3 + 2] + _normals[ib * 3 + 2] + _normals[ic * 3 + 2];
            }
            else
            {
                var ax = _positions[ia * 3];
                var ay = _positions[ia * 3 + 1];
                var az = _positions[ia * 3 + 2];
                var abx = _positions[ib * 3] - ax;
                var aby = _positions[ib * 3 + 1] - ay;
                var abz = _positions[ib * 3 + 2] - az;
                var acx = _positions[ic * 3] - ax;
                var acy = _positions[ic * 3 + 1] - ay;
                var acz = _positions[ic * 3 + 2] - az;
                nx = aby * acz - abz * acy;
                ny = abz * acx - abx * acz;
                nz = abx * acy - aby * acx;
            }

            var length = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (length > 1e-6f)
            {
                nx /= length;
                ny /= length;
                nz /= length;
            }
            else
            {
                nx = ny = nz = 0f;
            }

            _triNormals[t * 3] = nx;
            _triNormals[t * 3 + 1] = ny;
            _triNormals[t * 3 + 2] = nz;
        }
    }

    /// <summary>
    /// Builds the unique edge list. Only the wireframe mode needs it, and deduplicating
    /// 3 x triangleCount edges dominates load time on dense meshes, so it is deferred
    /// until the list is actually drawn.
    /// </summary>
    private void EnsureEdges()
    {
        if (!_edgesDirty)
        {
            return;
        }

        _edgesDirty = false;
        var triangles = _triangles;
        var seen = new HashSet<long>();
        var list = new List<int>(triangles.Length * 2);
        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            AddEdge(seen, list, triangles[i], triangles[i + 1]);
            AddEdge(seen, list, triangles[i + 1], triangles[i + 2]);
            AddEdge(seen, list, triangles[i + 2], triangles[i]);
        }

        _edges = list.ToArray();
        _glGeometryDirty = true;
    }

    private static void AddEdge(HashSet<long> seen, List<int> list, int a, int b)
    {
        var lo = Math.Min(a, b);
        var hi = Math.Max(a, b);
        var key = ((long)lo << 32) | (uint)hi;
        if (seen.Add(key))
        {
            list.Add(lo);
            list.Add(hi);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_positions.Length == 0)
        {
            return;
        }

        Focus();
        var point = e.GetCurrentPoint(this);
        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        _lastPointer = point.Position;
        _dragMode = point.Properties.IsLeftButtonPressed ? DragMode.Orbit
            : point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed ? DragMode.Pan
            : DragMode.None;
        if (_dragMode != DragMode.None)
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!ReferenceEquals(e.Pointer.Captured, this) || _dragMode == DragMode.None)
        {
            return;
        }

        var position = e.GetPosition(this);
        var dx = (float)(position.X - _lastPointer.X);
        var dy = (float)(position.Y - _lastPointer.Y);
        _lastPointer = position;

        if (_dragMode == DragMode.Orbit)
        {
            _camera.Orbit(dx, dy, Viewport);
        }
        else
        {
            _camera.Pan(dx, dy, Viewport);
        }

        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            _dragMode = DragMode.None;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragMode = DragMode.None;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_positions.Length == 0 || e.Delta.Y == 0)
        {
            return;
        }

        var point = e.GetPosition(this);
        var anchor = new Vector2((float)(point.X - Bounds.Width / 2), (float)(Bounds.Height / 2 - point.Y));
        _camera.Zoom(MathF.Pow(1.12f, -(float)e.Delta.Y), anchor / Viewport);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var opposite = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var handled = true;
        switch (e.Key)
        {
            case Key.W:
            case Key.A:
            case Key.S:
            case Key.D:
                _heldKeys.Add(e.Key);
                StartFrameTimer();
                break;
            case Key.LeftShift:
            case Key.RightShift:
                _heldKeys.Add(Key.LeftShift);
                break;
            case Key.D1:
                _camera.SetOrthogonal(opposite ? MathF.PI : 0, 0);
                InvalidateVisual();
                break;
            case Key.D3:
                _camera.SetOrthogonal(opposite ? MathF.PI / 2 : -MathF.PI / 2, 0);
                InvalidateVisual();
                break;
            case Key.D7:
                _camera.SetOrthogonal(0, opposite ? -MathF.PI / 2 : MathF.PI / 2);
                InvalidateVisual();
                break;
            case Key.F:
                _camera.Focus();
                InvalidateVisual();
                break;
            default:
                handled = false;
                break;
        }

        if (handled)
        {
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key is Key.LeftShift or Key.RightShift)
        {
            _heldKeys.Remove(Key.LeftShift);
        }
        else
        {
            _heldKeys.Remove(e.Key);
        }
    }

    protected override void OnLostFocus(Avalonia.Input.FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _heldKeys.Clear();
        StopFrameTimer();
    }

    private void StartFrameTimer()
    {
        if (_frameTimer is not null)
        {
            return;
        }

        _lastFrame = Stopwatch.GetTimestamp();
        _frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            if (!AdvanceCamera())
            {
                StopFrameTimer();
                return;
            }
            InvalidateVisual();
        });
        _frameTimer.Start();
    }

    private void StopFrameTimer()
    {
        _frameTimer?.Stop();
        _frameTimer = null;
    }

    private bool AdvanceCamera()
    {
        var forward = (_heldKeys.Contains(Key.W) ? 1 : 0) - (_heldKeys.Contains(Key.S) ? 1 : 0);
        var right = (_heldKeys.Contains(Key.D) ? 1 : 0) - (_heldKeys.Contains(Key.A) ? 1 : 0);
        if (forward == 0 && right == 0)
        {
            return false;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsed = Math.Min(0.05f, (float)Stopwatch.GetElapsedTime(_lastFrame, now).TotalSeconds);
        _lastFrame = now;
        var step = elapsed * (_heldKeys.Contains(Key.LeftShift) ? SprintMultiplier : 1f);
        _camera.Zoom(MathF.Exp(-forward * step * 1.5f), Vector2.Zero);
        _camera.Pan(-right * step * Viewport * 0.6f, 0, Viewport);
        return true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Painted in both modes: the GL surface covers it when it owns the viewport,
        // and any region the driver leaves untouched still gets the right colour.
        context.FillRectangle(BackgroundBrush, new Rect(Bounds.Size));

        if (UseGpu)
        {
            RenderGpu();
            return;
        }

        if (_triangles.Length == 0)
        {
            return;
        }

        RenderScene();
        if (_bitmap is not null)
        {
            context.DrawImage(_bitmap, new Rect(0, 0, Bounds.Width, Bounds.Height));
        }
    }

    /// <summary>
    /// Hands the current camera to the GL surface. The surface keeps the geometry and
    /// only re-uploads it when the mesh or the edge list changes, so a frame here is a
    /// matrix update plus a redraw request.
    /// </summary>
    private void RenderGpu()
    {
        var surface = _glSurface!;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var width = Math.Max(1, (int)Math.Round(Bounds.Width * scaling));
        var height = Math.Max(1, (int)Math.Round(Bounds.Height * scaling));

        if (Wireframe)
        {
            EnsureEdges();
        }

        if (_glGeometryDirty)
        {
            _glGeometryDirty = false;
            surface.SetGeometry(_positions, _normals, _triangles, _edges);
        }

        var mvp = _camera.BuildMvp(width, height, out var rot);
        surface.UpdateFrame(mvp, rot, Wireframe, DrawNormals && _hasVertexNormals);
        surface.RequestNextFrameRendering();
    }

    private void DrawOverlayContent(DrawingContext context)
    {
        if (_triangles.Length == 0)
        {
            DrawCenteredText(context, "No mesh loaded");
            return;
        }

        if (DrawText && _mesh is not null)
        {
            DrawOverlay(context);
        }
    }

    private void DrawCenteredText(DrawingContext context, string message)
    {
        var text = new FormattedText(message, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Typeface.Default, 13, Brushes.White);
        context.DrawText(text, new Point((Bounds.Width - text.Width) / 2, (Bounds.Height - text.Height) / 2));
    }

    private void DrawOverlay(DrawingContext context)
    {
        var lines = new List<string>
        {
            $"Version: {_mesh!.Version}",
            $"Type: {_mesh.Type}",
            $"Bones: {_mesh.Bones.Count}",
            $"Vertices: {_mesh.Mesh.Vertexes}",
            $"Triangles: {_mesh.Mesh.Faces}",
            "",
            "W/S  Zoom    A/D  Pan  (Shift: sprint)",
            "Left drag  Orbit    Right/Middle drag  Pan",
            "Wheel  Zoom at pointer    F  Focus",
            "1 / 3 / 7  Front / Right / Top",
        };
        var y = 8.0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                y += 6;
                continue;
            }
            var text = new FormattedText(line, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Typeface.Default, 12, Brushes.White);
            context.DrawText(text, new Point(10, y));
            y += text.Height + 2;
        }
    }

    private void RenderScene()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var width = (int)Math.Round(Bounds.Width * scaling);
        var height = (int)Math.Round(Bounds.Height * scaling);
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (width > MaxRenderWidth)
        {
            height = Math.Max(1, (int)Math.Round(height * (double)MaxRenderWidth / width));
            width = MaxRenderWidth;
        }

        EnsureTarget(width, height);

        ClearTarget();

        var mvp = _camera.BuildMvp(width, height, out var rot);
        TransformVertices(mvp);

        if (_sceneCutoffs is null) DrawGrid(mvp);

        if (Wireframe)
        {
            DrawWireframe();
        }
        else
        {
            DrawTriangles(rot);
        }

        if (DrawNormals && _hasVertexNormals)
        {
            DrawNormalLines(mvp);
        }

        Upload();
    }

    /// <summary>
    /// Clears colour and depth. Both buffers are written in full every frame, so the
    /// rows are spread across cores the same way the rasterizer splits the screen.
    /// </summary>
    private void ClearTarget()
    {
        var pixels = _pixels32;
        var depth = _depth;
        var width = _pixelWidth;
        var height = _pixelHeight;
        var bands = _bandCount;
        // A full-frame clear is memory-bandwidth bound; splitting it into many small
        // ranges costs more in thread wake-ups than it saves, so only very tall
        // viewports bother.
        if (bands <= 4)
        {
            Array.Fill(pixels, BackgroundPixel);
            Array.Clear(depth);
            return;
        }

        var bandHeight = _bandHeight;
        Parallel.For(0, bands, band =>
        {
            var top = band * bandHeight;
            var length = Math.Min(bandHeight, height - top) * width;
            Array.Fill(pixels, BackgroundPixel, top * width, length);
            Array.Clear(depth, top * width, length);
        });
    }

    private void EnsureTarget(int width, int height)
    {
        if (_bitmap is not null && _pixelWidth == width && _pixelHeight == height)
        {
            return;
        }

        _pixelWidth = width;
        _pixelHeight = height;
        _bitmap = new WriteableBitmap(new PixelSize(width, height), new Avalonia.Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _pixels32 = new int[width * height];
        Array.Fill(_pixels32, BackgroundPixel);
        _depth = new float[width * height];

        _bandHeight = Math.Max(1, (height + TargetBands - 1) / TargetBands);
        _bandCount = (height + _bandHeight - 1) / _bandHeight;
        if (_bandStart.Length < _bandCount + 1)
        {
            _bandStart = new int[_bandCount + 1];
        }

        if (_bandCursor.Length < _bandCount)
        {
            _bandCursor = new int[_bandCount];
        }
    }

    private void Upload()
    {
        if (_bitmap is null)
        {
            return;
        }

        using var framebuffer = _bitmap.Lock();
        var rowBytes = _pixelWidth * 4;
        if (framebuffer.RowBytes == rowBytes)
        {
            Marshal.Copy(_pixels32, 0, framebuffer.Address, _pixels32.Length);
            return;
        }

        for (var y = 0; y < _pixelHeight; y++)
        {
            Marshal.Copy(_pixels32, y * _pixelWidth, framebuffer.Address + y * framebuffer.RowBytes, _pixelWidth);
        }
    }

    private void TransformVertices(Matrix4x4 mvp)
    {
        var count = _positions.Length / 3;
        for (var i = 0; i < count; i++)
        {
            var index = i * 3;
            var clip = Vector4.Transform(
                new Vector4(_positions[index], _positions[index + 1], _positions[index + 2], 1f), mvp);
            var w = clip.W;
            _valid[i] = w > 0.0001f && _positions[index + 1] <= _ceiling;
            if (!_valid[i])
            {
                continue;
            }

            var invW = 1f / w;
            _screenX[i] = (clip.X * invW * 0.5f + 0.5f) * _pixelWidth;
            _screenY[i] = (0.5f - clip.Y * invW * 0.5f) * _pixelHeight;
            _screenZ[i] = _camera.Perspective ? invW : 1f - clip.Z;
        }
    }

    private void DrawGrid(Matrix4x4 mvp)
    {
        // Port of gui.utils.rendering.grid(360, 10): lines on the XZ plane.
        for (var step = 0; step < GridSteps; step++)
        {
            var t = GridSteps == 1 ? 0f : -GridHalfSize + 2f * GridHalfSize * step / (GridSteps - 1);
            DrawWorldLine(new Vector3(t, 0f, -GridHalfSize), new Vector3(t, 0f, GridHalfSize), mvp, GridShade);
            DrawWorldLine(new Vector3(-GridHalfSize, 0f, t), new Vector3(GridHalfSize, 0f, t), mvp, GridShade);
        }
    }

    private void DrawWorldLine(Vector3 a, Vector3 b, Matrix4x4 mvp, byte shade)
    {
        var ca = Vector4.Transform(new Vector4(a, 1f), mvp);
        var cb = Vector4.Transform(new Vector4(b, 1f), mvp);
        const float nearW = 0.0001f;
        if (ca.W < nearW && cb.W < nearW)
        {
            return;
        }

        // Clip against the camera plane so long ground lines stay correct.
        if (ca.W < nearW)
        {
            ca = Vector4.Lerp(ca, cb, (nearW - ca.W) / (cb.W - ca.W));
        }
        else if (cb.W < nearW)
        {
            cb = Vector4.Lerp(cb, ca, (nearW - cb.W) / (ca.W - cb.W));
        }

        var ax = (ca.X / ca.W * 0.5f + 0.5f) * _pixelWidth;
        var ay = (0.5f - ca.Y / ca.W * 0.5f) * _pixelHeight;
        var az = _camera.Perspective ? 1f / ca.W : 1f - ca.Z;
        var bx = (cb.X / cb.W * 0.5f + 0.5f) * _pixelWidth;
        var by = (0.5f - cb.Y / cb.W * 0.5f) * _pixelHeight;
        var bz = _camera.Perspective ? 1f / cb.W : 1f - cb.Z;
        RasterizeLine(ax, ay, az, bx, by, bz, unchecked((int)(0xFF000000u | ((uint)shade << 16) | ((uint)shade << 8) | shade)));
    }

    private void DrawTriangles(Matrix4x4 rot)
    {
        PrepareTriangles(rot);
        if (_visibleCount == 0)
        {
            return;
        }

        var height = _pixelHeight;
        if (_bandCount <= 1 || _visibleCount < 256)
        {
            for (var i = 0; i < _visibleCount; i++)
            {
                RasterizeVisible(i, 0, height - 1);
            }
            return;
        }

        BuildBands(_visibleMinY, _visibleMaxY, _visibleCount);
        var starts = _bandStart;
        var items = _bandItems;
        var bandHeight = _bandHeight;
        var bands = _bandCount;
        Parallel.For(0, bands, band =>
        {
            var top = band * bandHeight;
            var bottom = Math.Min(height - 1, top + bandHeight - 1);
            var end = starts[band + 1];
            for (var k = starts[band]; k < end; k++)
            {
                RasterizeVisible(items[k], top, bottom);
            }
        });
    }

    /// <summary>
    /// Culls and shades every triangle once, recording the screen-space row span so the
    /// parallel rasterizer can bucket them without repeating this work per band.
    /// </summary>
    private void PrepareTriangles(Matrix4x4 rot)
    {
        var triangles = _triangles;
        var triCount = triangles.Length / 3;
        if (_visibleIndex.Length < triCount * 3)
        {
            _visibleIndex = new int[triCount * 3];
            _visibleShade = new float[triCount];
            _visibleMinY = new int[triCount];
            _visibleMaxY = new int[triCount];
            _visibleSourceTriangle = new int[triCount];
        }

        var width = _pixelWidth;
        var height = _pixelHeight;
        var rz0 = rot.M31;
        var rz1 = rot.M32;
        var rz2 = rot.M33;
        var count = 0;
        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            var ia = triangles[i];
            var ib = triangles[i + 1];
            var ic = triangles[i + 2];
            if (!_valid[ia] || !_valid[ib] || !_valid[ic])
            {
                continue;
            }

            var ax = _screenX[ia];
            var ay = _screenY[ia];
            var bx = _screenX[ib];
            var by = _screenY[ib];
            var cx = _screenX[ic];
            var cy = _screenY[ic];

            var area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
            if (MathF.Abs(area) < 0.0001f)
            {
                continue;
            }

            // Back-face culling: after the index swap every visible face winds the same way.
            if (area > 0f)
            {
                continue;
            }

            var top = MathF.Min(ay, MathF.Min(by, cy));
            var bottom = MathF.Max(ay, MathF.Max(by, cy));
            if (bottom < 0f || top > height - 1)
            {
                continue;
            }

            var y0 = (int)MathF.Floor(top);
            var y1 = (int)MathF.Ceiling(bottom);
            if (y0 < 0) y0 = 0;
            if (y1 > height - 1) y1 = height - 1;
            if (y0 > y1)
            {
                continue;
            }

            var t = i / 3;
            var shade = 1f;
            var nx = _triNormals[t * 3];
            var ny = _triNormals[t * 3 + 1];
            var nz = _triNormals[t * 3 + 2];
            if (nx != 0f || ny != 0f || nz != 0f)
            {
                // rot is a pure rotation, so the transformed normal keeps unit length and
                // only its Z component matters for the lambert term.
                shade = MathF.Abs(nx * rz0 + ny * rz1 + nz * rz2) * 0.6f + 0.4f;
            }

            var slot = count * 3;
            _visibleSourceTriangle[count] = t;
            _visibleIndex[slot] = ia;
            _visibleIndex[slot + 1] = ib;
            _visibleIndex[slot + 2] = ic;
            _visibleShade[count] = 204f * shade;
            _visibleMinY[count] = y0;
            _visibleMaxY[count] = y1;
            count++;
        }

        _visibleCount = count;
    }

    /// <summary>Buckets row spans into horizontal bands for the parallel pass.</summary>
    private void BuildBands(int[] minYs, int[] maxYs, int count)
    {
        var bandHeight = _bandHeight;
        var bands = _bandCount;
        Array.Clear(_bandStart, 0, bands + 1);

        for (var i = 0; i < count; i++)
        {
            var b0 = minYs[i] / bandHeight;
            var b1 = maxYs[i] / bandHeight;
            for (var b = b0; b <= b1; b++)
            {
                _bandStart[b + 1]++;
            }
        }

        for (var b = 0; b < bands; b++)
        {
            _bandStart[b + 1] += _bandStart[b];
        }

        var total = _bandStart[bands];
        if (_bandItems.Length < total)
        {
            _bandItems = new int[total];
        }

        Array.Copy(_bandStart, _bandCursor, bands);
        for (var i = 0; i < count; i++)
        {
            var b0 = minYs[i] / bandHeight;
            var b1 = maxYs[i] / bandHeight;
            for (var b = b0; b <= b1; b++)
            {
                _bandItems[_bandCursor[b]++] = i;
            }
        }
    }

    private void RasterizeVisible(int v, int yStart, int yEnd)
    {
        var slot = v * 3;
        var ia = _visibleIndex[slot];
        var ib = _visibleIndex[slot + 1];
        var ic = _visibleIndex[slot + 2];

        var x0 = _screenX[ia];
        var y0 = _screenY[ia];
        var z0 = _screenZ[ia];
        var x1 = _screenX[ib];
        var y1 = _screenY[ib];
        var z1 = _screenZ[ib];
        var x2 = _screenX[ic];
        var y2 = _screenY[ic];
        var z2 = _screenZ[ic];

        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        var maxX = Math.Min(_pixelWidth - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        var minY = Math.Max(yStart, _visibleMinY[v]);
        var maxY = Math.Min(yEnd, _visibleMaxY[v]);
        if (minX > maxX || minY > maxY)
        {
            return;
        }

        var area = (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0);
        if (MathF.Abs(area) < 1e-6f)
        {
            return;
        }

        var invArea = 1f / area;
        var pixels = _pixels32;
        var depth = _depth;
        var width = _pixelWidth;

        // Edge functions are evaluated once per span and stepped by one pixel.
        var stepW0 = (y1 - y2) * invArea;
        var stepW1 = (y2 - y0) * invArea;
        var stepW2 = (y0 - y1) * invArea;
        var color = unchecked((int)(0xFF000000u | ((uint)_visibleShade[v] * 0x010101u)));
        var texture = _triangleTextures?[_visibleSourceTriangle[v]];
        var cutoff = _sceneCutoffs?[_visibleSourceTriangle[v]] ?? _alphaCutoff;
        var textureShade = _visibleShade[v] / 204f;
        var perspectiveTexture = texture is not null && _camera.Perspective;
        var uv0 = texture is null ? default : _uv[ia] * (perspectiveTexture ? z0 : 1f);
        var uv1 = texture is null ? default : _uv[ib] * (perspectiveTexture ? z1 : 1f);
        var uv2 = texture is null ? default : _uv[ic] * (perspectiveTexture ? z2 : 1f);

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var row = y * width;
            var px = minX + 0.5f;
            var w0 = ((x1 - px) * (y2 - py) - (y1 - py) * (x2 - px)) * invArea;
            var w1 = ((x2 - px) * (y0 - py) - (y2 - py) * (x0 - px)) * invArea;
            var w2 = ((x0 - px) * (y1 - py) - (y0 - py) * (x1 - px)) * invArea;
            for (var x = minX; x <= maxX; x++, w0 += stepW0, w1 += stepW1, w2 += stepW2)
            {
                // A small tolerance keeps shared edges watertight; without it the
                // 1px gap between adjacent triangles leaks the background through.
                if (w0 < -0.0005f || w1 < -0.0005f || w2 < -0.0005f)
                {
                    continue;
                }

                var inverseW = w0 * z0 + w1 * z1 + w2 * z2;
                var index = row + x;
                if (inverseW <= depth[index])
                {
                    continue;
                }

                if (texture is not null)
                {
                    var uv = uv0 * w0 + uv1 * w1 + uv2 * w2;
                    if (perspectiveTexture) uv /= inverseW;
                    var u = uv.X - MathF.Floor(uv.X);
                    var t = uv.Y - MathF.Floor(uv.Y);
                    var tx = Math.Clamp((int)(u * texture.Width), 0, texture.Width - 1);
                    var ty = Math.Clamp((int)(t * texture.Height), 0, texture.Height - 1);
                    var offset = (ty * texture.Width + tx) * 4;
                    var rgba = texture.Rgba;
                    if (rgba[offset + 3] < cutoff) continue;
                    var red = (uint)(rgba[offset] * textureShade);
                    var green = (uint)(rgba[offset + 1] * textureShade);
                    var blue = (uint)(rgba[offset + 2] * textureShade);
                    pixels[index] = unchecked((int)(0xFF000000u | (red << 16) | (green << 8) | blue));
                }
                else
                {
                    pixels[index] = color;
                }
                depth[index] = inverseW;
            }
        }
    }

    private void RasterizeLine(float x0, float y0, float z0, float x1, float y1, float z1, int color)
    {
        RasterizeLine(x0, y0, z0, x1, y1, z1, color, 0, _pixelHeight - 1);
    }

    private void RasterizeLine(float x0, float y0, float z0, float x1, float y1, float z1,
        int color, int yStart, int yEnd)
    {
        if (!ClipToScreen(ref x0, ref y0, ref z0, ref x1, ref y1, ref z1, yStart, yEnd))
        {
            return;
        }

        var dx = x1 - x0;
        var dy = y1 - y0;
        var steps = (int)(MathF.Max(MathF.Abs(dx), MathF.Abs(dy)) + 0.5f);
        if (steps <= 0)
        {
            return;
        }

        var stepX = dx / steps;
        var stepY = dy / steps;
        var stepZ = (z1 - z0) / steps;
        var x = x0 + 0.5f;
        var y = y0 + 0.5f;
        var z = z0;
        var pixels = _pixels32;
        var depth = _depth;
        var width = _pixelWidth;
        var height = _pixelHeight;
        for (var i = 0; i <= steps; i++, x += stepX, y += stepY, z += stepZ)
        {
            var px = (int)x;
            var py = (int)y;
            if ((uint)px < (uint)width && (uint)py < (uint)height)
            {
                var index = py * width + px;
                if (z > depth[index])
                {
                    depth[index] = z;
                    pixels[index] = color;
                }
            }
        }
    }

    /// <summary>
    /// Liang-Barsky clip against the pixel rectangle. Ground lines run far past the
    /// viewport, so trimming them first avoids thousands of useless steps per line.
    /// </summary>
    private bool ClipToScreen(ref float x0, ref float y0, ref float z0,
        ref float x1, ref float y1, ref float z1)
    {
        return ClipToScreen(ref x0, ref y0, ref z0, ref x1, ref y1, ref z1, 0f, _pixelHeight - 1f);
    }

    private bool ClipToScreen(ref float x0, ref float y0, ref float z0,
        ref float x1, ref float y1, ref float z1, float yMin, float yMax)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        var dz = z1 - z0;
        var t0 = 0f;
        var t1 = 1f;
        var right = _pixelWidth - 1f;

        if (!ClipTest(-dx, x0, ref t0, ref t1) ||
            !ClipTest(dx, right - x0, ref t0, ref t1) ||
            !ClipTest(-dy, y0 - yMin, ref t0, ref t1) ||
            !ClipTest(dy, yMax - y0, ref t0, ref t1))
        {
            return false;
        }

        if (t1 < 1f)
        {
            x1 = x0 + t1 * dx;
            y1 = y0 + t1 * dy;
            z1 = z0 + t1 * dz;
        }

        if (t0 > 0f)
        {
            x0 += t0 * dx;
            y0 += t0 * dy;
            z0 += t0 * dz;
        }

        return true;
    }

    private static bool ClipTest(float p, float q, ref float t0, ref float t1)
    {
        if (p == 0f)
        {
            return q >= 0f;
        }

        var r = q / p;
        if (p < 0f)
        {
            if (r > t1)
            {
                return false;
            }

            if (r > t0)
            {
                t0 = r;
            }
        }
        else
        {
            if (r < t0)
            {
                return false;
            }

            if (r < t1)
            {
                t1 = r;
            }
        }

        return true;
    }

    /// <summary>
    /// Wireframe pass. Edge spans are bucketed the same way triangles are, so the
    /// per-edge setup cost is paid in parallel instead of on one thread.
    /// </summary>
    private void DrawWireframe()
    {
        EnsureEdges();
        var edges = _edges;
        var lineCount = edges.Length / 2;
        if (lineCount == 0)
        {
            return;
        }

        if (_lineCoords.Length < lineCount * 6)
        {
            _lineCoords = new float[lineCount * 6];
            _lineMinY = new int[lineCount];
            _lineMaxY = new int[lineCount];
        }

        var height = _pixelHeight;
        var count = 0;
        for (var i = 0; i < lineCount; i++)
        {
            var a = edges[i * 2];
            var b = edges[i * 2 + 1];
            if (!_valid[a] || !_valid[b])
            {
                continue;
            }

            var ax = _screenX[a];
            var ay = _screenY[a];
            var bx = _screenX[b];
            var by = _screenY[b];
            if ((ay < 0f && by < 0f) || (ay > height - 1 && by > height - 1) ||
                (ax < 0f && bx < 0f) || (ax > _pixelWidth - 1 && bx > _pixelWidth - 1))
            {
                continue;
            }

            var slot = count * 6;
            _lineCoords[slot] = ax;
            _lineCoords[slot + 1] = ay;
            _lineCoords[slot + 2] = _screenZ[a];
            _lineCoords[slot + 3] = bx;
            _lineCoords[slot + 4] = by;
            _lineCoords[slot + 5] = _screenZ[b];

            var y0 = (int)MathF.Floor(MathF.Min(ay, by));
            var y1 = (int)MathF.Ceiling(MathF.Max(ay, by));
            if (y0 < 0) y0 = 0;
            if (y1 > height - 1) y1 = height - 1;
            if (y0 > y1)
            {
                continue;
            }

            _lineMinY[count] = y0;
            _lineMaxY[count] = y1;
            count++;
        }

        if (count == 0)
        {
            return;
        }

        if (_bandCount <= 1 || count < 256)
        {
            for (var i = 0; i < count; i++)
            {
                RasterizeEdge(i, 0, height - 1);
            }
            return;
        }

        BuildBands(_lineMinY, _lineMaxY, count);
        var starts = _bandStart;
        var items = _bandItems;
        var bandHeight = _bandHeight;
        var bands = _bandCount;
        Parallel.For(0, bands, band =>
        {
            var top = band * bandHeight;
            var bottom = Math.Min(height - 1, top + bandHeight - 1);
            var end = starts[band + 1];
            for (var k = starts[band]; k < end; k++)
            {
                RasterizeEdge(items[k], top, bottom);
            }
        });
    }

    private void RasterizeEdge(int index, int yStart, int yEnd)
    {
        var slot = index * 6;
        var coords = _lineCoords;
        RasterizeLine(
            coords[slot], coords[slot + 1], coords[slot + 2],
            coords[slot + 3], coords[slot + 4], coords[slot + 5],
            unchecked((int)0xFFCCCCCCu), yStart, yEnd);
    }

    private void DrawNormalLines(Matrix4x4 mvp)
    {
        var count = _positions.Length / 3;
        for (var i = 0; i < count; i++)
        {
            var p = new Vector3(_positions[i * 3], _positions[i * 3 + 1], _positions[i * 3 + 2]);
            var n = new Vector3(_normals[i * 3], _normals[i * 3 + 1], _normals[i * 3 + 2]);
            var tip = p + n * 0.1f;
            var ca = Vector4.Transform(new Vector4(p, 1f), mvp);
            var cb = Vector4.Transform(new Vector4(tip, 1f), mvp);
            if (ca.W <= 0.0001f || cb.W <= 0.0001f)
            {
                continue;
            }

            RasterizeLine(
                (ca.X / ca.W * 0.5f + 0.5f) * _pixelWidth,
                (0.5f - ca.Y / ca.W * 0.5f) * _pixelHeight,
                1f / ca.W,
                (cb.X / cb.W * 0.5f + 0.5f) * _pixelWidth,
                (0.5f - cb.Y / cb.W * 0.5f) * _pixelHeight,
                1f / cb.W,
                unchecked((int)(0xFF000000u | (204u << 16) | (26u << 8) | 77u)));
        }
    }
}

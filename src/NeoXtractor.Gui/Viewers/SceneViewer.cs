using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Gui.Viewers;

public sealed class SceneViewer : ViewerBase
{
    private readonly MeshRenderControl _render = new(allowGpu: false) { DrawText = false, DrawBones = false };
    private readonly ComboBox _chunks = new() { MinWidth = 145, IsVisible = false };
    private readonly ComboBox _layers = new()
    {
        ItemsSource = new[] { "Main models", "Include roofs", "Include scenery", "All + hidden" },
        MinWidth = 140,
    };
    private readonly Slider _height = new() { Minimum = 0, Maximum = 100, Value = 100, Width = 105 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 6) };
    private readonly WrapPanel _controls = new() { Margin = new Thickness(6, 5, 6, 0), IsVisible = false };
    private SceneLayout? _layout;
    private CancellationTokenSource? _loading;

    private IGimPreviewProvider? Provider => GameId is null ? null : GamePlugins.Get(GameId)?.GetCapability<IGimPreviewProvider>();
    internal bool Available => Provider is not null && Archive is { CanReloadEntries: true };
    public override string ViewerName => "SCN Preview";
    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string> { "scn" };

    public SceneViewer()
    {
        var reset = new Button { Content = "Fit scene" };
        var top = new Button { Content = "Top view" };
        var label = new TextBlock { Text = "Height" };
        ToolTip.SetTip(_height, "Lower to hide roofs and upper floors");
        ToolTip.SetTip(_layers, "Add roofs, distant scenery or hidden objects such as collision meshes");
        ToolTip.SetTip(_chunks, "View all models or isolate a single chunk");
        foreach (var control in new Control[] { _chunks, _layers, reset, top, label, _height })
        {
            control.Margin = new Thickness(4, 2);
            control.VerticalAlignment = VerticalAlignment.Center;
            _controls.Children.Add(control);
        }
        reset.Click += (_, _) =>
        {
            _height.Value = 100;
            _render.SetSceneView(top: false);
        };
        top.Click += (_, _) => _render.SetSceneView(top: true);
        _height.ValueChanged += (_, _) => _render.SetSceneCeiling((float)(_height.Value / 100));
        _chunks.SelectionChanged += async (_, _) =>
        {
            if (_layout is not null && _chunks.SelectedIndex >= 0) await ShowAsync();
        };
        _layers.SelectionChanged += async (_, _) =>
        {
            if (_layout is not null && _layers.SelectedIndex >= 0) await ShowAsync();
        };
        var layout = new DockPanel();
        layout[!DockPanel.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceBrush");
        DockPanel.SetDock(_controls, Dock.Top);
        DockPanel.SetDock(_status, Dock.Top);
        layout.Children.Add(_controls);
        layout.Children.Add(_status);
        layout.Children.Add(_render);
        Content = layout;
    }

    public override void SetFile(ArchiveEntry entry) => _ = SetFileAsync(entry);

    public override Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        return ShowAsync(entry.Data);
    }

    private async Task ShowAsync(byte[]? source = null)
    {
        if (Archive is not { CanReloadEntries: true } archive || Provider is not { } provider)
        {
            _status.Text = "This game profile or archive cannot load scene models.";
            return;
        }

        _loading?.Cancel();
        using var request = new CancellationTokenSource();
        _loading = request;
        var token = request.Token;
        _render.IsVisible = false;
        _render.UnloadMesh();
        _height.Value = 100;
        _status.Text = "Reading scene layout…";
        try
        {
            if (source is not null)
            {
                var parsed = await Task.Run(() => NeoXSceneReader.Read(archive, source, token), token);
                token.ThrowIfCancellationRequested();
                _chunks.ItemsSource = new[] { $"Overview ({parsed.Chunks.Count})" }
                    .Concat(parsed.Chunks.Select(c => $"{c.Name}  ({c.Instances.Count:N0})")).ToArray();
                _chunks.SelectedIndex = 0;
                _chunks.IsVisible = parsed.Chunks.Count > 1;
                _layers.SelectedIndex = parsed.Chunks.SelectMany(c => c.Instances)
                    .Select(m => m.Hidden ? (int)SceneModelLayer.Helper : (int)provider.ClassifySceneModel(m.Model))
                    .DefaultIfEmpty().Min();
                _controls.IsVisible = parsed.Chunks.Any(c => c.Instances.Count > 0);
                _layout = parsed;
            }

            if (_layout is not { } layout) return;
            var index = _chunks.SelectedIndex;
            IReadOnlyList<SceneChunk> selection = index > 0 ? [layout.Chunks[index - 1]] : layout.Chunks;
            var layer = (SceneModelLayer)_layers.SelectedIndex;
            var progress = new Progress<string>(text =>
            {
                if (ReferenceEquals(_loading, request)) _status.Text = text;
            });
            var scene = await Task.Run(() => SceneGeometry.Build(archive, provider, selection, layer, progress, token), token);
            token.ThrowIfCancellationRequested();
            if (scene.Loaded > 0)
            {
                _render.LoadScene(scene);
                _render.IsVisible = true;
            }
            _status.Text = scene.Loaded > 0
                ? $"{scene.Loaded:N0} instances · {scene.Textured:N0} textured · {scene.Triangles.Length / 3:N0} triangles · Static models only"
                : scene.Hidden > 0 ? "No visible models. Try All + hidden." : "No model geometry in this selection.";
            if (scene.Hidden > 0) _status.Text += $" · {scene.Hidden:N0} hidden";
            if (scene.Missing > 0) _status.Text += $"\nUnavailable models: {scene.Missing:N0} · {scene.FirstError}";
            if (layout.SkippedChunks > 0) _status.Text += $"\nSkipped chunks: {layout.SkippedChunks:N0}";
            if (layout.InvalidInstances > 0) _status.Text += $"\nInvalid instances: {layout.InvalidInstances:N0}";
            if (scene.Limited > 0)
                _status.Text += $"\nPreview limit reached. {scene.Limited:N0} instances omitted. Select a smaller chunk for more detail.";
            if (scene.TextureLimit) _status.Text += "\nTexture limit reached. Some surfaces are shown without textures.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or ArgumentException or
                                   OverflowException or InvalidOperationException or NotSupportedException)
        {
            if (!token.IsCancellationRequested)
                _status.Text = $"Cannot preview SCN: {e.Message}\nThe Code and Hex viewers are still available.";
        }
        finally
        {
            if (ReferenceEquals(_loading, request)) _loading = null;
        }
    }

    public override void UnloadFile()
    {
        _loading?.Cancel();
        _loading = null;
        _layout = null;
        _chunks.ItemsSource = null;
        _layers.SelectedIndex = -1;
        _controls.IsVisible = false;
        _render.UnloadMesh();
        _status.Text = string.Empty;
    }
}

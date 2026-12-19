using System.Xml;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.XmlConverter;

namespace NeoXtractor.Gui.Viewers;

/// <summary>Static albedo and bind-pose preview of a NeoX GIM and its local resources.</summary>
public sealed class GimViewer : ViewerBase
{
    private readonly MeshRenderControl _render = new(allowGpu: false) { DrawBones = false, DrawText = false };
    private readonly TextBlock _status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private CancellationTokenSource? _loading;

    private readonly ComboBox _variants = new() { IsVisible = false, MinWidth = 155 };
    private int[] _ids = [];
    private ArchiveEntry? _entry;

    private IGimPreviewProvider? Provider => GameId is null ? null : GamePlugins.Get(GameId)?.GetCapability<IGimPreviewProvider>();
    internal bool Available => Provider is not null && Archive is { CanReloadEntries: true };

    public GimViewer()
    {
        var layout = new DockPanel();
        layout[!DockPanel.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceBrush");
        _variants.Margin = new Avalonia.Thickness(10, 6, 10, 0);
        _status.Margin = new Avalonia.Thickness(10, 6);
        DockPanel.SetDock(_variants, Dock.Top);
        layout.Children.Add(_variants);
        _variants.SelectionChanged += async (_, _) =>
        {
            if (_entry is { } entry && _variants.SelectedIndex >= 0)
                await ShowVariantAsync(entry);
        };
        var details = new ScrollViewer
        {
            MaxHeight = 126,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _status,
        };
        DockPanel.SetDock(details, Dock.Top);
        layout.Children.Add(details);
        layout.Children.Add(_render);
        Content = layout;
    }

    public override string ViewerName => "GIM Preview";
    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string> { "gim" };
    public override void SetFile(ArchiveEntry entry) => _ = SetFileAsync(entry);

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        if (Provider is not { } provider || !Available)
        {
            _status.Text = "This archive or game profile does not support GIM preview.";
            return;
        }
        var source = entry.SourceData is { } original && original.AsSpan().StartsWith(CustomBinParser.Magic)
            ? original : entry.Data;
        var file = entry.Filename.Replace('\\', '/');
        if (file.EndsWith(".gim.xml", StringComparison.OrdinalIgnoreCase)) file = file[..^4];
        if (!file.EndsWith(".gim", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entry.SourceExtension.TrimStart('.'), "gim", StringComparison.OrdinalIgnoreCase))
            file = Path.ChangeExtension(file, ".gim");
        if (!file.EndsWith(".gim", StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "This entry is not a GIM model descriptor.";
            return;
        }

        _file = file;
        _source = source;
        _ids = provider.Variants(file).ToArray();
        _variants.ItemsSource = new[] { "Automatic" }.Concat(_ids.Select(id => $"Skin {id}")).ToArray();
        _variants.IsVisible = _ids.Length > 0;
        _variants.SelectedIndex = _ids.Length == 1 ? 1 : 0;
        _entry = entry;
        await ShowVariantAsync(entry);
    }

    private string _file = "";
    private byte[] _source = [];

    private async Task ShowVariantAsync(ArchiveEntry entry)
    {
        if (Archive is not { } archive || Provider is not { } provider || entry != _entry) return;
        _loading?.Cancel();
        _render.UnloadMesh();
        var file = _file;
        var source = _source;
        var index = _variants.SelectedIndex;
        int? variant = index > 0 ? _ids[index - 1] : null;
        using var request = new CancellationTokenSource();
        _loading = request;
        _status.Text = "Resolving GIM mesh, materials and static attachments…";
        try
        {
            var scene = await Task.Run(() => provider.Load(archive, file, source, variant, TextureViewer.ConvertEntry, request.Token), request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(_loading, request)) return;
            _render.LoadMesh(scene.Mesh, scene.FaceTextures, scene.AlphaCutoff);
            _status.Text = $"{scene.ModelCount} model(s) · {scene.TexturedParts}/{scene.Parts} textured submeshes · Static, albedo only";
            if (scene.Diagnostics.Count > 0)
                _status.Text += "\nMissing or skipped: " + string.Join(", ", scene.Diagnostics.Distinct());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or ArgumentException or
                                  OverflowException or InvalidOperationException or NotSupportedException)
        {
            if (ReferenceEquals(_loading, request))
                _status.Text = $"Cannot preview GIM: {e.Message}\nThe Code and Hex viewers are still available.";
        }
        finally
        {
            if (ReferenceEquals(_loading, request)) _loading = null;
        }
    }

    public override void UnloadFile()
    {
        _entry = null;
        _source = [];
        _variants.IsVisible = false;
        var prior = _loading;
        _loading = null;
        prior?.Cancel();
        _render.UnloadMesh();
        _status.Text = string.Empty;
    }

}

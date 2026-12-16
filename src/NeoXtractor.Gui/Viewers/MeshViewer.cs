using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Mesh.Formats;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Gui.Theme;

namespace NeoXtractor.Gui.Viewers;

/// <summary>Mesh viewer (gui/widgets/viewers/mesh_viewer).</summary>
public sealed class MeshViewer : ViewerBase
{
    private readonly MeshRenderControl _render = new();
    private readonly CheckBox _wireframe = new() { Content = "Wireframe Mode" };
    private readonly CheckBox _bones = new() { Content = "Show Bones", IsChecked = true };
    private readonly CheckBox _normals = new() { Content = "Show Normals" };
    private readonly CheckBox _text = new() { Content = "Show Text", IsChecked = true };
    private readonly TextBlock _status = new() { IsVisible = false };
    private readonly ComboBox _exportFormat = new() { Width = 250 };
    private readonly Button _export = new() { Content = "Export..." };
    private readonly TextBlock _exportStatus = new() { IsVisible = false, Opacity = 0.85 };
    private CancellationTokenSource? _loadCancellation;
    private long _loadGeneration;
    private MeshData? _mesh;
    private string _entryName = "mesh";
    private string _entryExtension = ".mesh";
    private byte[]? _rawBytes;

    /// <summary>Key of the "write the extracted file as-is" export choice.</summary>
    private const string OriginalFormatKey = "original";

    public MeshViewer()
    {
        _wireframe.IsCheckedChanged += (_, _) =>
        {
            _render.Wireframe = _wireframe.IsChecked == true;
            _render.InvalidateVisual();
        };
        _bones.IsCheckedChanged += (_, _) => _render.DrawBones = _bones.IsChecked == true;
        _normals.IsCheckedChanged += (_, _) =>
        {
            _render.DrawNormals = _normals.IsChecked == true;
            _render.InvalidateVisual();
        };
        _text.IsCheckedChanged += (_, _) =>
        {
            _render.DrawText = _text.IsChecked == true;
            _render.InvalidateVisual();
        };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Margin = new Thickness(0, 0, 0, 6),
        };
        controls.Children.Add(_wireframe);
        controls.Children.Add(_bones);
        controls.Children.Add(_normals);
        controls.Children.Add(_text);

        // Export row: pick a writer, then pick where to save it. The list comes
        // from MeshConverter, so every format the CLI supports shows up here.
        _exportFormat.Items.Add(new ExportChoice(OriginalFormatKey, "Keep origin", string.Empty));
        foreach (var format in MeshConverter.Formats)
        {
            _exportFormat.Items.Add(new ExportChoice(
                format.Key, $"{format.Name} (*{format.Extension})", format.Extension));
        }
        if (_exportFormat.ItemCount > 0)
        {
            var preferred = ReadDefaultExportFormat();
            _exportFormat.SelectedIndex = 0;
            foreach (var item in _exportFormat.Items)
            {
                if (item is ExportChoice choice &&
                    string.Equals(choice.Key, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    _exportFormat.SelectedItem = choice;
                    break;
                }
            }
        }
        _export.Click += async (_, _) => await ExportAsync();

        var exportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 6),
        };
        exportRow.Children.Add(new TextBlock
        {
            Text = "Export format:",
            VerticalAlignment = VerticalAlignment.Center,
        });
        exportRow.Children.Add(_exportFormat);
        exportRow.Children.Add(_export);
        exportRow.Children.Add(_exportStatus);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        layout.Children.Add(controls);
        Grid.SetRow(exportRow, 1);
        layout.Children.Add(exportRow);
        Grid.SetRow(_status, 2);
        layout.Children.Add(_status);
        Grid.SetRow(_render, 3);
        layout.Children.Add(_render);
        Content = layout;
    }

    public override string ViewerName => "Mesh Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string> { "mesh" };

    public override void SetFile(ArchiveEntry entry) => _ = SetFileAsync(entry);

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        _entryName = Path.GetFileNameWithoutExtension(
            string.IsNullOrEmpty(entry.Basename) ? entry.Filename : entry.Basename);
        if (string.IsNullOrEmpty(_entryName))
        {
            _entryName = "mesh";
        }
        _rawBytes = entry.Data;
        _entryExtension = string.IsNullOrEmpty(entry.Extension)
            ? ".mesh"
            : entry.Extension.StartsWith('.') ? entry.Extension : $".{entry.Extension}";
        // Re-read every load so a change in the settings window applies without a restart.
        _render.MsaaSamples = MeshRenderControl.ReadMsaaPreference();
        var generation = _loadGeneration;
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var token = cancellation.Token;
        // Capture the bytes before the entry can be released or replaced.
        var bytes = entry.Data;
        var gameId = GameId;
        _status.Text = "Loading mesh...";
        _status.IsVisible = true;
        try
        {
            var mesh = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var gameParser = gameId is null ? null : GamePlugins.Get(gameId)?.GetCapability<IMeshParser>();
                return new MeshLoader(gameParser).LoadFromBytes(bytes);
            }, token);
            if (token.IsCancellationRequested || generation != _loadGeneration) return;
            if (mesh is null)
            {
                _status.Text = "Failed to parse mesh data.";
                return;
            }
            _mesh = mesh;
            _render.LoadMesh(mesh);
            _status.IsVisible = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested && generation == _loadGeneration)
            {
                _status.Text = $"Failed to parse mesh data: {exception.Message}";
            }
        }
    }

    public override void UnloadFile()
    {
        _loadGeneration++;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
        _mesh = null;
        _rawBytes = null;
        _render.UnloadMesh();
        _status.IsVisible = false;
        _exportStatus.IsVisible = false;
    }

    /// <summary>
    /// Writes the loaded mesh with the format picked in the toolbar. The writer
    /// runs on a worker; the picker and status live on the UI thread.
    /// </summary>
    private async Task ExportAsync()
    {
        if (_exportFormat.SelectedItem is not ExportChoice choice)
        {
            return;
        }

        var isOriginal = string.Equals(choice.Key, OriginalFormatKey, StringComparison.OrdinalIgnoreCase);
        var mesh = _mesh;
        var extension = isOriginal ? _entryExtension : choice.Extension;
        if (isOriginal ? _rawBytes is null : mesh is null)
        {
            return;
        }
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export mesh",
            SuggestedFileName = $"{_entryName}{extension}",
            DefaultExtension = extension.TrimStart('.'),
            FileTypeChoices =
            [
                new FilePickerFileType(isOriginal ? "Keep origin" : choice.Display)
                {
                    Patterns = [$"*{extension}"],
                },
            ],
        });
        if (file is null)
        {
            return;
        }

        try
        {
            byte[] bytes;
            if (isOriginal)
            {
                bytes = _rawBytes!;
            }
            else
            {
                var format = MeshConverter.Find(choice.Key)
                    ?? throw new InvalidOperationException($"Unknown mesh format: {choice.Key}");
                bytes = await Task.Run(() => format.Writer(mesh!));
            }

            await File.WriteAllBytesAsync(file.Path.LocalPath, bytes);
            _exportStatus.Text =
                $"Exported {Path.GetFileName(file.Path.LocalPath)} ({bytes.Length:N0} bytes)";
            _exportStatus.IsVisible = true;
            Log.Info($"Mesh exported to {file.Path.LocalPath} as {choice.Key} ({bytes.Length} bytes)");
        }
        catch (Exception exception)
        {
            _exportStatus.Text = $"Export failed: {exception.Message}";
            _exportStatus.IsVisible = true;
            Log.Error($"Mesh export failed: {exception.Message}");
        }
    }

    /// <summary>Format pre-selected in the Export row; set in the Settings window.</summary>
    private static string ReadDefaultExportFormat()
    {
        try
        {
            var settings = (Application.Current as App)?.SettingsManager;
            var value = settings?.GetString("export.mesh_format", OriginalFormatKey);
            return string.IsNullOrEmpty(value) ? OriginalFormatKey : value;
        }
        catch (Exception)
        {
            return "gltf";
        }
    }

    /// <summary>One entry of the export drop-down; <c>original</c> writes the raw bytes.</summary>
    private sealed record ExportChoice(string Key, string Display, string Extension)
    {
        public override string ToString() => Display;
    }
}

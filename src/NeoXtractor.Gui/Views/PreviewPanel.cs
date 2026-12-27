using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;
using NeoXtractor.Gui.Utils;
using NeoXtractor.Gui.Viewers;

namespace NeoXtractor.Gui.Views;

/// <summary>Preview area with viewer selector (gui/widgets/preview_widget.py).</summary>
public sealed class PreviewPanel : UserControl
{
    public const string SelectEntryText = "Select an entry to preview.";

    private readonly TextBlock _fileName = new()
    {
        Text = "Preview",
        FontSize = 16,
        FontWeight = FontWeight.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock _details = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ComboBox _selector = new() { Width = 142 };
    private readonly Button _export = new() { Content = "Export", IsEnabled = false };
    private readonly Button _exportPng;
    private readonly StackPanel _exportButtons = new() { Orientation = Orientation.Horizontal };
    private readonly Button _openViewer = new() { Content = "Open viewer", IsEnabled = false };
    private readonly WrapPanel _actions = new() { IsVisible = false };
    private readonly TextBlock _message = new()
    {
        Text = SelectEntryText,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Grid _viewerHost = new();
    private readonly List<ViewerBase> _viewers;
    private ArchiveEntry? _currentEntry;
    private ViewerBase? _currentViewer;
    private bool _updatingSelector;
    private bool _actionsEnabled = true;
    private int _loadGeneration;

    public PreviewPanel()
    {
        _viewers = ViewerRegistry.CreateAll();
        foreach (var viewer in _viewers)
        {
            viewer.IsVisible = false;
            viewer.Transitions =
            [
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(120),
                },
            ];
            _viewerHost.Children.Add(viewer);
            _selector.Items.Add(viewer.ViewerName);
        }

        _selector.SelectionChanged += (_, _) =>
        {
            if (!_updatingSelector && _selector.SelectedIndex >= 0 && _selector.SelectedIndex < _viewers.Count)
            {
                SelectViewer(_viewers[_selector.SelectedIndex]);
            }
        };

        _details[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush");
        _selector.Margin = new Thickness(0, 0, 6, 4);
        _export.Margin = _selector.Margin;
        _exportPng = _viewers.OfType<TextureViewer>().Single().DetachPngButton();
        _exportPng.Margin = _selector.Margin;
        _exportPng.IsVisible = false;
        _openViewer.Margin = new Thickness(0, 0, 0, 4);
        _export.Click += (_, _) => ExportRequested?.Invoke();
        _openViewer.Click += (_, _) =>
        {
            if (_currentViewer is { } viewer)
            {
                OpenViewerRequested?.Invoke(viewer.GetType());
            }
        };
        _actions.Children.Add(_selector);
        _exportButtons.Children.Add(_export);
        _exportButtons.Children.Add(_exportPng);
        _actions.Children.Add(_exportButtons);
        _actions.Children.Add(_openViewer);
        var header = new Border
        {
            Padding = new Thickness(10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new StackPanel { Spacing = 4, Children = { _fileName, _details, _actions } },
        };
        header[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        header[!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceBrush");

        var content = new Grid();
        content.Children.Add(_viewerHost);
        content.Children.Add(_message);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(header);
        Grid.SetRow(content, 1);
        layout.Children.Add(content);
        Content = layout;
        SetHeading(null, null);
    }

    public IReadOnlyList<ViewerBase> Viewers => _viewers;
    public event Action? ExportRequested;
    public event Action<Type>? OpenViewerRequested;

    /// <summary>Supplies the archive and its game to each built-in viewer.</summary>
    public void SetArchive(IArchiveReader? archive, string? gameId)
    {
        foreach (var viewer in _viewers)
        {
            viewer.Archive = archive;
            viewer.GameId = gameId;
        }
    }

    public ArchiveEntry? CurrentEntry => _currentEntry;

    internal void SetActionsEnabled(bool enabled)
    {
        _actionsEnabled = enabled;
        UpdateActions();
    }

    public void Clear()
    {
        _loadGeneration++;
        _currentEntry = null;
        HideCurrentViewer();
        _message.Text = SelectEntryText;
        _message.IsVisible = true;
        SetHeading(null, null);
        _selector.SelectedIndex = -1;
        _actions.IsVisible = false;
        UpdateActions();
    }

    internal void ShowPendingEntry(string displayName)
    {
        Clear();
        SetHeading(displayName, null);
        _message.Text = "Loading preview…";
    }

    internal void ShowUnavailable() => _message.Text = "Preview unavailable for this entry.";

    internal void UpdateEntryName(string displayName)
    {
        var metadata = _currentEntry is { } entry
            ? $"{NpkUtil.FormatBytes(entry.FileOriginalLength)} · Signature 0x{entry.FileSignature:x}"
            : null;
        SetHeading(displayName, metadata);
    }

    public void SetFile(ArchiveEntry entry) => _ = SetFileAsync(entry);

    public Task SetFileAsync(ArchiveEntry entry, string? displayName = null) =>
        BeginEntry(entry, displayName, out var index) ? ShowViewerAsync(_viewers[index]) : Task.CompletedTask;

    public void SelectViewer(ViewerBase viewer) => _ = ShowViewerAsync(viewer);

    public void ReloadCurrentViewer()
    {
        if (_currentViewer is not null && _currentEntry is not null)
        {
            _ = ShowViewerAsync(_currentViewer);
        }
    }

    private bool BeginEntry(ArchiveEntry entry, string? displayName, out int index)
    {
        Clear();
        _currentEntry = entry;
        UpdateEntryName(displayName ?? entry.Filename);
        _actions.IsVisible = true;
        UpdateActions();

        var isText = entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Text);
        index = ViewerRegistry.FindBestViewerIndex(_viewers, entry.Extension, isText, entry.SourceExtension);
        if (index >= 0)
        {
            return true;
        }

        _message.Text = "No previewer available for this file type";
        _message.IsVisible = true;
        return false;
    }

    private void SetHeading(string? path, string? metadata)
    {
        var normalized = path?.Replace('\\', '/');
        var separator = normalized?.LastIndexOf('/') ?? -1;
        _fileName.Text = normalized is { Length: > 0 } ? normalized[(separator + 1)..] : "Preview";
        var directory = separator > 0 ? normalized![..separator] : null;
        _details.Text = directory is not null && metadata is not null
            ? $"{directory} · {metadata}"
            : directory ?? metadata;
        _details.IsVisible = !string.IsNullOrEmpty(_details.Text);
        ToolTip.SetTip(_fileName, path);
        ToolTip.SetTip(_details, _details.Text);
    }

    private void UpdateActions()
    {
        _selector.IsEnabled = _actionsEnabled;
        _exportButtons.IsEnabled = _actionsEnabled && _currentEntry is not null;
        _export.IsEnabled = _currentEntry is not null;
        _exportPng.IsVisible = _currentViewer is TextureViewer;
        _openViewer.IsEnabled = _actionsEnabled && _currentViewer is not null;
    }

    private void HideCurrentViewer()
    {
        if (_currentViewer is { } viewer)
        {
            viewer.IsVisible = false;
            TryUnload(viewer);
            _currentViewer = null;
        }
    }

    private async Task ShowViewerAsync(ViewerBase viewer)
    {
        var generation = ++_loadGeneration;
        _message.Text = "Loading preview…";
        _message.IsVisible = viewer is not SceneViewer;
        HideCurrentViewer();

        _currentViewer = viewer;
        viewer.Opacity = viewer is SceneViewer ? 1 : 0;
        viewer.IsVisible = true;
        UpdateActions();
        var index = _viewers.IndexOf(viewer);
        if (index >= 0 && _selector.SelectedIndex != index)
        {
            _updatingSelector = true;
            try
            {
                _selector.SelectedIndex = index;
            }
            finally
            {
                _updatingSelector = false;
            }
        }

        if (_currentEntry is null)
        {
            _message.IsVisible = false;
            viewer.Opacity = 1;
            return;
        }

        try
        {
            await viewer.SetFileAsync(_currentEntry);
            if (generation == _loadGeneration)
            {
                _message.IsVisible = false;
                viewer.Opacity = 1;
            }
        }
        catch (Exception exception)
        {
            if (generation != _loadGeneration)
            {
                return;
            }
            viewer.IsVisible = false;
            Log.Warning($"Preview failed: {exception.Message}");
            _message.Text = exception.Message;
            _message.IsVisible = true;
        }
    }

    private static void TryUnload(ViewerBase viewer)
    {
        try
        {
            viewer.UnloadFile();
        }
        catch (Exception)
        {
            // Viewer cleanup must never break the preview panel.
        }
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Cocos;
using NeoXtractor.Core.Images;
using NeoXtractor.Gui.Theme;

namespace NeoXtractor.Gui.Viewers;

/// <summary>
/// Cocos UI viewer with a visual scene tab, a raw JSON tab and a node
/// inspector (gui/widgets/viewers/cocos_viewer.py). Selection, zoom/pan,
/// animation playback and inspector editing are supported; drag-to-move is not.
/// </summary>
public sealed class CocosViewer : ViewerBase
{
    private const int PreviewByteCount = 256;
    private const double PlaybackFps = 60.0;
    private const string JsonTabHeader = "JSON";
    private const string AllClipsLabel = "All clips";

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly TextBox _json;
    private readonly CocosSceneControl _scene = new();
    private readonly TreeView _tree = new();
    private readonly ComboBox _animations = new() { MinWidth = 180, IsEnabled = false };
    private readonly Button _playButton = new() { Content = "Play", IsEnabled = false };
    private readonly Button _restartButton = new() { Content = "Restart", IsEnabled = false };
    private readonly Button _fitButton = new() { Content = "Fit", IsEnabled = false };
    private readonly TextBlock _message = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Foreground = ThemeBrushes.TextSecondary,
    };

    private readonly Dictionary<string, TreeViewItem> _treeItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _treeParents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _nodes = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer;

    private readonly TextBlock _inspectorName = new()
    {
        FontWeight = FontWeight.Bold,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private readonly TextBlock _inspectorClass = new()
    {
        FontSize = 11,
        Foreground = ThemeBrushes.TextSecondary,
        Margin = new Thickness(0, 0, 0, 4),
    };

    private readonly TextBox _nodeName = new();
    private readonly NumericUpDown _posX;
    private readonly NumericUpDown _posY;
    private readonly NumericUpDown _sizeW;
    private readonly NumericUpDown _sizeH;
    private readonly NumericUpDown _scaleX;
    private readonly NumericUpDown _scaleY;
    private readonly NumericUpDown _rotX;
    private readonly NumericUpDown _rotY;
    private readonly NumericUpDown _anchorX;
    private readonly NumericUpDown _anchorY;
    private readonly NumericUpDown _alpha;
    private readonly CheckBox _visible = new() { Content = "Visible" };
    private readonly StackPanel _inspectorBody = new() { Spacing = 3 };
    private string? _inspectorPath;
    private NodeSnapshot? _snapshot;
    private bool _suppressInspector;

    private JsonObject? _document;
    private JsonObject? _root;
    private JsonObject? _animation;
    private JsonObject? _fullAnimation;
    private CocosResourceResolver? _resolver;
    private CocosAnimationOverrides? _overrides;
    private string? _clipName;
    private bool _useFullTimeline;
    private string _entryName = string.Empty;
    private string _description = string.Empty;
    private double _cursor;
    private bool _playing;
    private bool _syncingTree;
    private bool _updatingAnimations;

    public CocosViewer()
    {
        _json = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Space Mono,Consolas,monospace"),
            FontSize = 12,
            BorderThickness = new Thickness(0),
        };

        _posX = Number(-100000, 100000);
        _posY = Number(-100000, 100000);
        _sizeW = Number(0, 100000, 1);
        _sizeH = Number(0, 100000, 1);
        _scaleX = Number(-100, 100, 0.1);
        _scaleY = Number(-100, 100, 0.1);
        _rotX = Number(-3600, 3600, 1);
        _rotY = Number(-3600, 3600, 1);
        _anchorX = Number(0, 1, 0.05);
        _anchorY = Number(0, 1, 0.05);
        _alpha = Number(0, 255, 1);

        var showTree = new CheckBox { Content = "Tree" };
        var showInspector = new CheckBox { Content = "Inspector" };
        var toolbar = new StackPanel { Margin = new Thickness(8, 4, 8, 6), Spacing = 3 };
        var actions = new WrapPanel();
        foreach (var button in new Control[] { _animations, _playButton, _restartButton, _fitButton, showTree, showInspector })
        {
            button.Margin = new Thickness(0, 2, 8, 2);
            actions.Children.Add(button);
        }
        toolbar.Children.Add(actions);
        toolbar.Children.Add(_message);

        var treeBorder = new Border
        {
            Child = _tree,
            Background = ThemeBrushes.Surface,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Border,
        };

        var sceneBorder = new Border
        {
            Child = _scene,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Border,
        };

        var visual = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("280,6,*,6,260"),
            Margin = new Thickness(0, 0, 4, 4),
        };
        visual.Children.Add(treeBorder);
        var splitter = new GridSplitter
        {
            Background = ThemeBrushes.Border,
            ResizeDirection = GridResizeDirection.Columns,
        };
        Grid.SetColumn(splitter, 1);
        visual.Children.Add(splitter);
        Grid.SetColumn(sceneBorder, 2);
        visual.Children.Add(sceneBorder);

        var inspectorBorder = new Border
        {
            Child = new ScrollViewer { Content = BuildInspectorPanel() },
            Background = ThemeBrushes.Surface,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 6, 8, 6),
        };
        Grid.SetColumn(inspectorBorder, 4);
        visual.Children.Add(inspectorBorder);

        var previousMode = -1;
        visual.SizeChanged += (_, e) =>
        {
            var mode = e.NewSize.Width >= 940 ? 2 : e.NewSize.Width >= 640 ? 1 : 0;
            if (previousMode == mode || e.NewSize.Width <= 0) return;
            previousMode = mode;
            showTree.IsChecked = mode >= 1;
            showInspector.IsChecked = mode >= 2;
            UpdatePanels();
        };
        showTree.IsCheckedChanged += (_, _) =>
        {
            if (showTree.IsChecked == true && visual.Bounds.Width < 800) showInspector.IsChecked = false;
            UpdatePanels();
        };
        showInspector.IsCheckedChanged += (_, _) =>
        {
            if (showInspector.IsChecked == true && visual.Bounds.Width < 800) showTree.IsChecked = false;
            UpdatePanels();
        };

        void UpdatePanels()
        {
            var tree = showTree.IsChecked == true;
            var inspector = showInspector.IsChecked == true;
            treeBorder.IsVisible = splitter.IsVisible = tree;
            inspectorBorder.IsVisible = inspector;
            visual.ColumnDefinitions[0].Width = new GridLength(tree ? (previousMode == 2 ? 280 : 210) : 0);
            visual.ColumnDefinitions[1].Width = new GridLength(tree ? 6 : 0);
            visual.ColumnDefinitions[3].Width = new GridLength(inspector ? 6 : 0);
            visual.ColumnDefinitions[4].Width = new GridLength(inspector ? 260 : 0);
        }

        var jsonBorder = new Border
        {
            Child = _json,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Border,
            Margin = new Thickness(0, 0, 4, 4),
        };

        var tabs = new TabControl { SelectedIndex = 0, Margin = new Thickness(4, 0, 0, 0) };
        tabs.Items.Add(new TabItem { Header = "Visual", Content = visual });
        tabs.Items.Add(new TabItem { Header = JsonTabHeader, Content = jsonBorder });

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Background = ThemeBrushes.Surface };
        layout.Children.Add(toolbar);
        Grid.SetRow(tabs, 1);
        layout.Children.Add(tabs);
        Content = layout;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += OnPlaybackTick;

        _playButton.Click += (_, _) => TogglePlayback();
        _restartButton.Click += (_, _) =>
        {
            _cursor = 0.0;
            RefreshScene();
        };
        _fitButton.Click += (_, _) => _scene.Fit();
        _animations.SelectionChanged += (_, _) => OnAnimationChanged();
        _tree.SelectionChanged += (_, _) => OnTreeSelectionChanged();
        _scene.NodeSelected += path => SelectPath(path, syncTree: true);
        _scene.MissingChanged += UpdateResourceStatus;
    }

    public override string ViewerName => "Cocos UI Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string>
    {
        "csb", "cjson", "json", "plist", "atlas", "fnt",
    };

    public override void SetFile(ArchiveEntry entry)
    {
        _entryName = entry.Filename;

        try
        {
            UnloadFile();
            LoadEntry(entry);
        }
        catch (Exception exception)
        {
            ShowMessage($"Failed to decode Cocos UI file '{entry.Filename}': {exception.Message}", error: true);
        }
    }

    public override void UnloadFile()
    {
        _timer.Stop();
        _playing = false;
        _playButton.Content = "Play";
        _playButton.IsEnabled = false;
        _restartButton.IsEnabled = false;
        _fitButton.IsEnabled = false;
        _document = null;
        _root = null;
        _animation = null;
        _fullAnimation = null;
        _overrides = null;
        _clipName = null;
        _useFullTimeline = false;
        _cursor = 0.0;
        _resolver?.Clear();
        _resolver = null;
        _scene.SetDocument(null, 1.0, 1.0, null, null, null);
        _tree.Items.Clear();
        _treeItems.Clear();
        _treeParents.Clear();
        _updatingAnimations = true;
        _animations.Items.Clear();
        _animations.SelectedIndex = -1;
        _animations.IsEnabled = false;
        _updatingAnimations = false;
        _json.Text = string.Empty;
        _message.Text = string.Empty;
        _description = string.Empty;
        ToolTip.SetTip(_message, null);
        _nodes.Clear();
        LoadInspector(null);
    }

    private void LoadEntry(ArchiveEntry entry)
    {
        byte[] data = entry.Data;
        string extension = entry.Extension.ToLowerInvariant();
        bool isCsb = extension == "csb" || entry.Filename.EndsWith(".csb", StringComparison.OrdinalIgnoreCase);

        if (isCsb)
        {
            data = Decompress(data);

            // Some packages ship zlib-compressed JSON instead of FlatBuffers.
            if (TryDecodeText(data, out string compressedText) &&
                TryPrettyJson(compressedText, requireContainer: true, out string prettyJson))
            {
                _json.Text = prettyJson;
                if (TryShowDocument(prettyJson))
                {
                    return;
                }

                ShowMessage("Cocos JSON document has no UI root; showing raw JSON.");
                return;
            }
        }
        else if (!TryDecodeText(data, out _))
        {
            _json.Text =
                $"Failed to decode Cocos UI file: the payload is not UTF-8 text.\n\n{HexPreview(data)}";
            ShowMessage("The payload is not UTF-8 text; see the JSON tab.", error: true);
            return;
        }

        if (!isCsb)
        {
            string text = StrictUtf8.GetString(data);
            if (extension is "json" or "cjson")
            {
                _json.Text = TryPrettyJson(text, requireContainer: false, out string pretty) ? pretty : text;
                if (TryShowDocument(_json.Text))
                {
                    return;
                }
            }
            else
            {
                _json.Text = text;
            }

            ShowMessage("Text-only preview: this file has no binary scene to render.");
            return;
        }

        // Real .csb files are FlatBuffers binaries, which are not UTF-8 text.
        JsonNode parsed = CocosBinaryParser.Parse(data, entry.Filename);
        _json.Text = parsed.ToJsonString(IndentedJson);

        if (parsed is JsonObject document &&
            document["root"] is JsonObject root)
        {
            AttachDocument(document, root);
            return;
        }

        string error = CocosRuntime.Text(parsed["error"]) ?? "no UI root node";
        ShowMessage($"Failed to decode Cocos UI file '{entry.Filename}': {error}", error: true);
    }

    private bool TryShowDocument(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject document)
            {
                return false;
            }

            // Spine exports have no UI node tree; the Python viewer renders a
            // static summary instead of a scene (cocos_viewer.py:574), so do
            // the same and list the animation names in the tree.
            if (CocosRuntime.Text(document["format"]) == "spine-json")
            {
                ShowSpineSummary(document);
                return true;
            }

            if (document["root"] is JsonObject root)
            {
                AttachDocument(document, root);
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    /// <summary>Static summary for Spine JSON documents (no bone interpolation playback).</summary>
    private void ShowSpineSummary(JsonObject document)
    {
        _document = document;
        _root = null;
        _animation = null;
        _fullAnimation = null;
        _overrides = null;
        _json.Text = document.ToJsonString(IndentedJson);

        var skeleton = document["skeleton"] as JsonObject;
        var version = CocosRuntime.Text(skeleton?["spine"]) ?? "-";
        var boneCount = (document["bones"] as JsonArray)?.Count ?? 0;
        var animations = document["animations"] as JsonObject;
        var animationCount = animations?.Count ?? 0;

        _tree.Items.Clear();
        _treeItems.Clear();
        _treeParents.Clear();
        _nodes.Clear();
        LoadInspector(null);

        if (animations is not null)
        {
            foreach (var pair in animations)
            {
                _tree.Items.Add(new TreeViewItem
                {
                    Header = new TextBlock { Text = pair.Key, FontSize = 12 },
                });
            }
        }

        _animations.Items.Clear();
        _animations.IsEnabled = false;
        _playButton.IsEnabled = false;
        _restartButton.IsEnabled = false;
        _fitButton.IsEnabled = false;
        _scene.SetDocument(null, 1.0, 1.0, null, null, null);

        var names = animations is null
            ? string.Empty
            : string.Join(", ", animations.Select(pair => pair.Key).Take(6));
        _message.Text = $"Spine {version} · Bones: {boneCount} · Animations: {animationCount}" +
                        (names.Length > 0 ? $": {names}" : string.Empty);
        _message.Foreground = ThemeBrushes.TextSecondary;
    }

    private void AttachDocument(JsonObject document, JsonObject root)
    {
        _document = document;
        _root = root;
        _animation = document["animation"] as JsonObject;
        _fullAnimation = BuildFullTimeline(_animation);
        _resolver = new CocosResourceResolver(Archive, DecodePng, _entryName);
        var projects = _resolver.ExpandProjects(root);
        var (x, y, width, height) = CocosRuntime.CanvasBounds(root);

        BuildTree(root);
        SetupAnimations();

        _scene.SetDocument(root, width, height, _resolver, null, null, new Point(x, y));
        _restartButton.IsEnabled = _playButton.IsEnabled;
        _fitButton.IsEnabled = true;

        _description = $"{_nodes.Count} nodes · {Math.Ceiling(width)}x{Math.Ceiling(height)}" +
            (projects > 0 ? $" · {projects} subprojects" : string.Empty) +
            (Archive is null ? " · no archive (textures unavailable)" : string.Empty);
        UpdateResourceStatus(_resolver);

        _scene.Fit();
        RefreshScene();
    }

    private void UpdateResourceStatus(CocosResourceResolver resolver)
    {
        var missing = resolver.Missing;
        ShowMessage((missing.Count == 0 ? "" : $"{missing.Count} unavailable · ") + _description);
        ToolTip.SetTip(_message, missing.Count == 0 ? _entryName :
            _entryName + "\nUnavailable resources\n" + string.Join("\n", missing.Take(16)) +
            (missing.Count > 16 ? $"\n… and {missing.Count - 16} more" : string.Empty));
    }

    private void BuildTree(JsonObject root)
    {
        _tree.Items.Clear();
        _treeItems.Clear();
        _treeParents.Clear();
        _nodes.Clear();

        var rootItem = new TreeViewItem
        {
            Header = BuildHeader(root),
            Tag = CocosRuntime.RootPath(root),
            IsExpanded = true,
        };
        _tree.Items.Add(rootItem);
        var rootPath = CocosRuntime.RootPath(root);
        _treeItems[rootPath] = rootItem;
        IndexNodes(root, rootPath);
        AddChildren(rootItem, root, rootPath, 0);
    }

    private void IndexNodes(JsonObject node, string path)
    {
        _nodes[path] = node;
        if (node["children"] is not JsonArray children) return;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] is not JsonObject child) continue;
            var childPath = CocosRuntime.ChildPath(path, child, i);
            _treeParents[childPath] = path;
            IndexNodes(child, childPath);
        }
    }

    private void AddChildren(TreeViewItem parentItem, JsonObject node, string path, int depth)
    {
        if (depth > 256 || node["children"] is not JsonArray children)
        {
            return;
        }

        for (int index = 0; index < children.Count; index++)
        {
            if (children[index] is not JsonObject child)
            {
                continue;
            }

            string childPath = CocosRuntime.ChildPath(path, child, index);
            var item = new TreeViewItem
            {
                Header = BuildHeader(child),
                Tag = childPath,
                IsExpanded = depth < (_nodes.Count > 1000 ? 1 : 3),
            };
            parentItem.Items.Add(item);
            _treeItems[childPath] = item;
            if (child["children"] is not JsonArray { Count: > 0 }) continue;
            if (item.IsExpanded) AddChildren(item, child, childPath, depth + 1);
            else
            {
                item.Items.Add(string.Empty);
                item.PropertyChanged += OnExpand;
            }

            void OnExpand(object? sender, AvaloniaPropertyChangedEventArgs args)
            {
                if (args.Property != TreeViewItem.IsExpandedProperty || !item.IsExpanded) return;
                item.PropertyChanged -= OnExpand;
                item.Items.Clear();
                AddChildren(item, child, childPath, depth + 1);
            }
        }
    }

    private static Control BuildHeader(JsonObject node)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = CocosRuntime.NodeLabel(node), FontSize = 12 });
        panel.Children.Add(new TextBlock
        {
            Text = CocosRuntime.NodeClass(node) is { Length: > 0 } classname ? classname : "Unknown",
            FontSize = 11,
            Foreground = ThemeBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private void SetupAnimations()
    {
        _timer.Stop();
        _playing = false;
        _playButton.Content = "Play";
        _cursor = 0.0;
        _clipName = null;

        JsonArray? timelines = _animation?["timelines"] as JsonArray;
        bool hasTimelines = timelines is { Count: > 0 };

        _updatingAnimations = true;
        _animations.Items.Clear();

        if (!hasTimelines)
        {
            _animations.SelectedIndex = -1;
            _animations.IsEnabled = false;
            _updatingAnimations = false;
            _playButton.IsEnabled = false;
            return;
        }

        JsonArray? clips = _animation?["clips"] as JsonArray;
        string? activeName = CocosRuntime.Text(_animation?["activeAnimationName"]) ??
            CocosRuntime.Text(_animation?["currentAnimationName"]);
        var clipNames = new List<string>();
        if (clips is not null)
        {
            foreach (JsonNode? entry in clips)
            {
                if (entry is JsonObject clip && CocosRuntime.Text(clip["name"]) is { Length: > 0 } name)
                {
                    clipNames.Add(name);
                }
            }
        }

        int activeIndex = 0;
        if (clipNames.Count > 1)
        {
            // Offer the whole timeline (every clip back to back) next to the single clips.
            _animations.Items.Add(AllClipsLabel);
        }

        foreach (string name in clipNames)
        {
            _animations.Items.Add(name);
            if (activeIndex == 0 &&
                !string.IsNullOrEmpty(activeName) &&
                string.Equals(name, activeName, StringComparison.Ordinal))
            {
                activeIndex = _animations.ItemCount - 1;
            }
        }

        if (_animations.ItemCount == 0)
        {
            _animations.SelectedIndex = -1;
            _animations.IsEnabled = false;
            _clipName = null;
            _useFullTimeline = false;
        }
        else
        {
            _animations.IsEnabled = true;
            _animations.SelectedIndex = activeIndex;
            string? selected = _animations.Items[activeIndex] as string;
            _useFullTimeline = string.Equals(selected, AllClipsLabel, StringComparison.Ordinal);
            _clipName = _useFullTimeline ? null : selected;
        }
        _updatingAnimations = false;

        _playButton.IsEnabled = hasTimelines;
        StartPlayback();
    }

    private static JsonObject? BuildFullTimeline(JsonObject? animation)
    {
        if (animation?["timelines"] is not JsonArray timelines ||
            timelines.Count == 0 ||
            animation["clips"] is not JsonArray clips ||
            clips.Count == 0)
        {
            return null;
        }

        int start = int.MaxValue;
        int end = int.MinValue;
        foreach (JsonNode? entry in clips)
        {
            if (entry is not JsonObject clip)
            {
                continue;
            }

            start = Math.Min(start, CocosRuntime.Integer(clip["startIndex"]));
            end = Math.Max(end, CocosRuntime.Integer(clip["endIndex"]));
        }

        if (start > end)
        {
            return null;
        }

        return new JsonObject
        {
            ["timelines"] = timelines.DeepClone(),
            ["clips"] = new JsonArray(new JsonObject
            {
                ["name"] = AllClipsLabel,
                ["startIndex"] = start,
                ["endIndex"] = end,
            }),
            ["duration"] = end - start + 1,
        };
    }

    private void OnAnimationChanged()
    {
        if (_updatingAnimations)
        {
            return;
        }

        string? selected = _animations.SelectedItem as string;
        _useFullTimeline = string.Equals(selected, AllClipsLabel, StringComparison.Ordinal);
        _clipName = _useFullTimeline ? null : selected;
        _cursor = 0.0;
        RefreshScene();
    }

    private void TogglePlayback()
    {
        if (!_playButton.IsEnabled)
        {
            return;
        }

        if (_playing)
        {
            _timer.Stop();
            _playing = false;
            _playButton.Content = "Play";
            return;
        }

        StartPlayback();
    }

    private void StartPlayback()
    {
        if (_document is null)
        {
            return;
        }

        _timer.Start();
        _playing = true;
        _playButton.Content = "Pause";
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (_document is null)
        {
            _timer.Stop();
            _playing = false;
            _playButton.Content = "Play";
            return;
        }

        double speed = CocosRuntime.Number(_animation?["speed"], 1.0);
        if (speed <= 0.0)
        {
            speed = 1.0;
        }

        _cursor += 0.033 * PlaybackFps * speed;
        RefreshScene();
    }

    private void RefreshScene()
    {
        if (_document is null || _root is null)
        {
            return;
        }

        JsonObject? animation = _useFullTimeline ? _fullAnimation : _animation;
        _overrides = animation?["timelines"] is JsonArray { Count: > 0 }
            ? CocosRuntime.BuildAnimationState(animation, _useFullTimeline ? AllClipsLabel : _clipName, _cursor, _root)
            : null;
        _scene.SetOverrides(_overrides);
    }

    private void OnTreeSelectionChanged()
    {
        if (_syncingTree)
        {
            return;
        }

        TreeViewItem item;
        if (_tree.SelectedItem is TreeViewItem selected)
        {
            item = selected;
        }
        else if (_tree.SelectedItems.Count > 0 && _tree.SelectedItems[0] is TreeViewItem first)
        {
            item = first;
        }
        else
        {
            return;
        }

        if (item.Tag is string path)
        {
            SelectPath(path, syncTree: false);
        }
    }

    private void SelectPath(string? path, bool syncTree)
    {
        _scene.SelectedPath = path;
        LoadInspector(path);
        if (!syncTree || string.IsNullOrEmpty(path))
        {
            return;
        }

        _syncingTree = true;
        try
        {
            var parents = new Stack<string>();
            var current = path;
            while (_treeParents.TryGetValue(current, out var parent))
            {
                parents.Push(parent);
                current = parent;
            }

            foreach (var ancestor in parents)
                if (_treeItems.TryGetValue(ancestor, out var parentItem)) parentItem.IsExpanded = true;
            if (!_treeItems.TryGetValue(path, out var item)) return;
            // Newly expanded containers must be attached before TreeView can keep the selection.
            if (!item.IsLoaded && _tree.IsVisible) _tree.UpdateLayout();
            _tree.SelectedItem = item;
            item.IsSelected = true;
            item.BringIntoView();
        }
        finally
        {
            _syncingTree = false;
        }
    }

    private static NumericUpDown Number(double minimum, double maximum, double increment = 1) => new()
    {
        Minimum = (decimal)minimum,
        Maximum = (decimal)maximum,
        Increment = (decimal)increment,
        FormatString = "0.####",
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    private static Control Row(string label, Control editor)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("70,*"),
            Margin = new Thickness(0, 0, 0, 2),
        };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushes.TextSecondary,
        });
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }

    private Control BuildInspectorPanel()
    {
        _inspectorBody.Children.Add(new TextBlock
        {
            Text = "Node Inspector",
            FontWeight = FontWeight.Bold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        _inspectorBody.Children.Add(_inspectorName);
        _inspectorBody.Children.Add(_inspectorClass);

        _nodeName.IsEnabled = false;
        _nodeName.LostFocus += (_, _) => ApplyInspector();
        _nodeName.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyInspector();
            }
        };
        _inspectorBody.Children.Add(Row("Name", _nodeName));

        var numberRows = new (string Label, NumericUpDown Control)[]
        {
            ("X", _posX),
            ("Y", _posY),
            ("Width", _sizeW),
            ("Height", _sizeH),
            ("Scale X", _scaleX),
            ("Scale Y", _scaleY),
            ("Rot X", _rotX),
            ("Rot Y", _rotY),
            ("Anchor X", _anchorX),
            ("Anchor Y", _anchorY),
            ("Alpha", _alpha),
        };
        foreach (var (label, control) in numberRows)
        {
            control.ValueChanged += (_, _) => ApplyInspector();
            _inspectorBody.Children.Add(Row(label, control));
        }

        _visible.IsCheckedChanged += (_, _) => ApplyInspector();
        _inspectorBody.Children.Add(_visible);

        var reset = new Button
        {
            Content = "Reset",
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        reset.Click += (_, _) => ResetInspector();
        _inspectorBody.Children.Add(reset);

        SetInspectorEnabled(false);
        return _inspectorBody;
    }

    /// <summary>Fills the inspector from the selected node, mirroring NodeInspector.set_node.</summary>
    private void LoadInspector(string? path)
    {
        _inspectorPath = path;
        _suppressInspector = true;
        try
        {
            if (path is null || !_nodes.TryGetValue(path, out JsonObject? node))
            {
                _inspectorName.Text = "-";
                _inspectorClass.Text = string.Empty;
                _nodeName.Text = string.Empty;
                _snapshot = null;
                SetInspectorEnabled(false);
                return;
            }

            SetInspectorEnabled(true);
            _inspectorName.Text = CocosRuntime.NodeLabel(node);
            _inspectorClass.Text = CocosRuntime.NodeClass(node);
            _nodeName.Text = TextValue(node["name"]);

            double x = CocosRuntime.DictFloat(node["position"], "x");
            double y = CocosRuntime.DictFloat(node["position"], "y");
            double width = CocosRuntime.DictFloat(node["size"], "width");
            double height = CocosRuntime.DictFloat(node["size"], "height");
            double scaleX = CocosRuntime.DictFloat(node["scale"], "x", 1.0);
            double scaleY = CocosRuntime.DictFloat(node["scale"], "y", 1.0);
            double rotX = CocosRuntime.DictFloat(node["rotationSkew"], "x");
            double rotY = CocosRuntime.DictFloat(node["rotationSkew"], "y");
            double anchorX = CocosRuntime.DictFloat(node["anchorPoint"], "x");
            double anchorY = CocosRuntime.DictFloat(node["anchorPoint"], "y");
            double alpha = CocosRuntime.Number(node["alpha"], 255.0);
            bool visible = CocosRuntime.Bool(node["visible"], true);

            _posX.Value = (decimal)x;
            _posY.Value = (decimal)y;
            _sizeW.Value = (decimal)width;
            _sizeH.Value = (decimal)height;
            _scaleX.Value = (decimal)scaleX;
            _scaleY.Value = (decimal)scaleY;
            _rotX.Value = (decimal)rotX;
            _rotY.Value = (decimal)rotY;
            _anchorX.Value = (decimal)anchorX;
            _anchorY.Value = (decimal)anchorY;
            _alpha.Value = (decimal)alpha;
            _visible.IsChecked = visible;

            _snapshot = new NodeSnapshot(
                _nodeName.Text ?? string.Empty,
                x, y, width, height, scaleX, scaleY, rotX, rotY, anchorX, anchorY, alpha, visible);
        }
        finally
        {
            _suppressInspector = false;
        }
    }

    /// <summary>Writes the inspector values back into the node JSON (NodeInspector._apply_changes).</summary>
    private void ApplyInspector()
    {
        if (_suppressInspector || _inspectorPath is null)
        {
            return;
        }
        if (!_nodes.TryGetValue(_inspectorPath, out JsonObject? node))
        {
            return;
        }

        node["name"] = _nodeName.Text ?? string.Empty;
        SetVector(node, "position", "x", Value(_posX), "y", Value(_posY));
        SetVector(node, "size", "width", Value(_sizeW), "height", Value(_sizeH));
        SetVector(node, "scale", "x", Value(_scaleX), "y", Value(_scaleY));
        SetVector(node, "rotationSkew", "x", Value(_rotX), "y", Value(_rotY));
        SetVector(node, "anchorPoint", "x", Value(_anchorX), "y", Value(_anchorY));
        node["visible"] = _visible.IsChecked == true;
        node["alpha"] = (int)Math.Round(Value(_alpha));

        _scene.InvalidateVisual();
    }

    private void ResetInspector()
    {
        if (_snapshot is null || _inspectorPath is null)
        {
            return;
        }

        _suppressInspector = true;
        try
        {
            _nodeName.Text = _snapshot.Name;
            _posX.Value = (decimal)_snapshot.X;
            _posY.Value = (decimal)_snapshot.Y;
            _sizeW.Value = (decimal)_snapshot.Width;
            _sizeH.Value = (decimal)_snapshot.Height;
            _scaleX.Value = (decimal)_snapshot.ScaleX;
            _scaleY.Value = (decimal)_snapshot.ScaleY;
            _rotX.Value = (decimal)_snapshot.RotationX;
            _rotY.Value = (decimal)_snapshot.RotationY;
            _anchorX.Value = (decimal)_snapshot.AnchorX;
            _anchorY.Value = (decimal)_snapshot.AnchorY;
            _alpha.Value = (decimal)_snapshot.Alpha;
            _visible.IsChecked = _snapshot.Visible;
        }
        finally
        {
            _suppressInspector = false;
        }

        ApplyInspector();
    }

    private void SetInspectorEnabled(bool enabled)
    {
        _nodeName.IsEnabled = enabled;
        foreach (var control in new[] { _posX, _posY, _sizeW, _sizeH, _scaleX, _scaleY, _rotX, _rotY, _anchorX, _anchorY, _alpha })
        {
            control.IsEnabled = enabled;
        }

        _visible.IsEnabled = enabled;
    }

    private static void SetVector(JsonObject node, string key, string fieldA, double a, string fieldB, double b)
    {
        if (node[key] is not JsonObject vector)
        {
            vector = new JsonObject();
            node[key] = vector;
        }

        vector[fieldA] = a;
        vector[fieldB] = b;
    }

    private static double Value(NumericUpDown control) => (double)(control.Value ?? 0m);

    private static string TextValue(JsonNode? node)
    {
        try
        {
            return node?.GetValue<string>() ?? string.Empty;
        }
        catch (Exception)
        {
            return node?.ToString() ?? string.Empty;
        }
    }

    private sealed record NodeSnapshot(
        string Name,
        double X,
        double Y,
        double Width,
        double Height,
        double ScaleX,
        double ScaleY,
        double RotationX,
        double RotationY,
        double AnchorX,
        double AnchorY,
        double Alpha,
        bool Visible);

    private void ShowMessage(string text, bool error = false)
    {
        _message.Text = text;
        _message.Foreground = error ? ThemeBrushes.Error : ThemeBrushes.TextSecondary;
    }

    private static ImageData? DecodePng(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            using var bitmap = new Bitmap(stream);
            PixelSize size = bitmap.PixelSize;
            int width = size.Width;
            int height = size.Height;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            using var writeable = new WriteableBitmap(
                size,
                new Vector(96.0, 96.0),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);
            using ILockedFramebuffer framebuffer = writeable.Lock();
            bitmap.CopyPixels(framebuffer);

            var rgba = new byte[width * height * 4];
            var row = new byte[framebuffer.RowBytes];
            int rowBytes = Math.Min(row.Length, width * 4);
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(framebuffer.Address, y * framebuffer.RowBytes), row, 0, rowBytes);
                int target = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int source = x * 4;
                    rgba[target + source] = row[source + 2];
                    rgba[target + source + 1] = row[source + 1];
                    rgba[target + source + 2] = row[source];
                    rgba[target + source + 3] = row[source + 3];
                }
            }

            return new ImageData(width, height, rgba);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryDecodeText(byte[] data, out string text)
    {
        try
        {
            text = StrictUtf8.GetString(data);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool TryPrettyJson(string text, bool requireContainer, out string pretty)
    {
        string trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (requireContainer && !trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            pretty = text;
            return false;
        }

        try
        {
            JsonNode? node = JsonNode.Parse(trimmed);
            if (node is not null)
            {
                pretty = node.ToJsonString(IndentedJson);
                return true;
            }
        }
        catch (JsonException)
        {
        }

        pretty = text;
        return false;
    }

    private static string HexPreview(byte[] data)
    {
        int count = Math.Min(data.Length, PreviewByteCount);
        var builder = new StringBuilder();
        builder.Append("Preview (first ").Append(count.ToString(CultureInfo.InvariantCulture)).AppendLine(" bytes):");

        for (int offset = 0; offset < count; offset += 16)
        {
            int lineLength = Math.Min(16, count - offset);
            builder.Append(offset.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");

            for (int index = 0; index < 16; index++)
            {
                if (index < lineLength)
                {
                    builder.Append(data[offset + index].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                }
                else
                {
                    builder.Append("   ");
                }
            }

            builder.Append(" |");
            for (int index = 0; index < lineLength; index++)
            {
                byte value = data[offset + index];
                builder.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
            }

            builder.AppendLine("|");
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static byte[] Decompress(byte[] data)
    {
        // Only inflate when the payload really carries a zlib header; .csb files are
        // usually raw FlatBuffers and ZLibStream would reject the first bytes.
        if (data.Length < 2 || (data[0] & 0x0F) != 8 || ((data[0] << 8) | data[1]) % 31 != 0)
        {
            return data;
        }

        try
        {
            using var input = new MemoryStream(data);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (Exception)
        {
            return data;
        }
    }
}

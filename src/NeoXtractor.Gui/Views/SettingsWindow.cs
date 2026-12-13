using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mesh.Formats;
using NeoXtractor.Gui.Settings;
using NeoXtractor.Gui.Theme;

namespace NeoXtractor.Gui.Views;

/// <summary>Application settings window (gui/windows/settings_window.py).</summary>
public sealed class SettingsWindow : Window
{
    private readonly SettingsManager _settings;
    private readonly ThemeManager _themeManager;

    private readonly ComboBox _themeCombo = new() { Width = 240 };
    private readonly ComboBox _backendCombo = new();
    private readonly ComboBox _msaaCombo = new();
    private readonly CheckBox _texturesToPng = new() { Content = "Convert textures to PNG" };
    private readonly ComboBox _jobs = new();
    private readonly ComboBox _audioCombo = new();
    private readonly ComboBox _nbsCombo = new();
    private readonly ComboBox _meshFormatCombo = new();
    private readonly CheckBox _dedupeCheck = new();
    private readonly TextBlock _themeDescription = new();
    private readonly TextBlock _currentBackend = new();
    private readonly TextBlock _msaaHint = HintText(
        "Applies to the GPU mesh viewer the next time a mesh is opened.");
    private readonly TextBlock _audioWarning = new();
    private readonly TextBlock _nbsWarning = new();

    private string _initialTheme = "system";

    public SettingsWindow(SettingsManager settings, ThemeManager theme)
    {
        _settings = settings;
        _themeManager = theme;

        Title = "Settings";
        MinWidth = 800;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeBrushes.Background;

        // General keeps the application/graphics options; everything that
        // controls what gets written to disk lives under Export.
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem
        {
            Header = "General",
            Content = new ScrollViewer
            {
                Content = GroupPanel(BuildAppearanceGroup(), BuildGraphicsGroup()),
            },
        });
        tabs.Items.Add(new TabItem
        {
            Header = "Export",
            Content = new ScrollViewer
            {
                Content = GroupPanel(BuildExportGroup(), BuildImageGroup(), BuildMeshGroup(), BuildAudioGroup(), BuildVideoGroup()),
            },
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var apply = new Button { Content = "Apply", MinWidth = 80 };
        apply.Click += (_, _) => SaveSettings();
        var save = new Button { Content = "Save", MinWidth = 80, IsDefault = true };
        save.Click += (_, _) =>
        {
            SaveSettings();
            Close();
        };
        actions.Children.Add(apply);
        actions.Children.Add(save);

        var layout = new Grid
        {
            Margin = new Thickness(16),
            RowDefinitions = new RowDefinitions("*,Auto"),
        };
        Grid.SetRow(tabs, 0);
        Grid.SetRow(actions, 1);
        layout.Children.Add(tabs);
        layout.Children.Add(actions);

        Content = layout;
        LoadSettings();
    }

    private static StackPanel GroupPanel(params Control[] groups)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Spacing = 10 };
        foreach (var group in groups)
        {
            panel.Children.Add(group);
        }
        return panel;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        Foreground = ThemeBrushes.Text,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// Grouped section (Avalonia has no built-in GroupBox): a titled, bordered panel.
    /// </summary>
    private static Control Group(string header, Control content)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = header,
            Foreground = ThemeBrushes.Text,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(content);

        return new Border
        {
            BorderBrush = ThemeBrushes.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10),
            Child = panel,
        };
    }

    private static TextBlock HintText(string text) => new()
    {
        Text = text,
        Foreground = ThemeBrushes.TextSecondary,
        FontStyle = FontStyle.Italic,
        TextWrapping = TextWrapping.Wrap,
    };

    private Control BuildAppearanceGroup()
    {
        var panel = new StackPanel { Spacing = 6 };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Label("Theme:"));

        _themeCombo.Items.Add(new OptionItem("System", null));
        foreach (var (id, info) in _themeManager.AvailableThemes)
        {
            _themeCombo.Items.Add(new OptionItem(info.Name, id));
        }
        _themeCombo.SelectionChanged += (_, _) => UpdateThemeDescription();
        row.Children.Add(_themeCombo);
        panel.Children.Add(row);

        _themeDescription.Foreground = ThemeBrushes.TextSecondary;
        _themeDescription.FontStyle = FontStyle.Italic;
        _themeDescription.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(_themeDescription);

        return Group("Appearance Settings", panel);
    }

    private Control BuildGraphicsGroup()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,*") };

        var options = new StackPanel { Spacing = 4 };
        options.Children.Add(Label("Graphics API:"));

        foreach (var (value, name) in GraphicsBackend.Available())
        {
            _backendCombo.Items.Add(new OptionItem(name, value));
        }
        _backendCombo.SelectionChanged += (_, _) => UpdateCurrentBackend();
        options.Children.Add(_backendCombo);

        _currentBackend.Foreground = ThemeBrushes.Text;
        options.Children.Add(_currentBackend);

        var aaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        aaRow.Children.Add(Label("Anti-aliasing:"));
        _msaaCombo.Items.Add(new OptionItem("Off", 0));
        _msaaCombo.Items.Add(new OptionItem("2x MSAA", 2));
        _msaaCombo.Items.Add(new OptionItem("4x MSAA", 4));
        _msaaCombo.Items.Add(new OptionItem("8x MSAA", 8));
        aaRow.Children.Add(_msaaCombo);
        options.Children.Add(aaRow);

        options.Children.Add(_msaaHint);

        options.Children.Add(new TextBlock
        {
            Text = "The graphics API is chosen while the window system starts, so a change takes effect after a restart.",
            Foreground = ThemeBrushes.Text,
            TextWrapping = TextWrapping.Wrap,
        });

        Grid.SetColumn(options, 0);
        grid.Children.Add(options);

        var preview = new Border
        {
            MinWidth = 100,
            MaxWidth = 300,
            MinHeight = 120,
            Margin = new Thickness(12, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#000000"), 0),
                    new GradientStop(Color.Parse("#ff0000"), 1),
                },
            },
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M 50,5 L 95,95 L 5,95 Z"),
                Fill = new SolidColorBrush(Color.Parse("#66ffffff")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(12),
            },
        };
        Grid.SetColumn(preview, 1);
        grid.Children.Add(preview);

        return Group("Graphics Settings", grid);
    }

    private Control BuildExportGroup()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Label("Export workers:"));
        _jobs.Items.Add(new OptionItem("Auto (up to 8)", 0));
        for (var i = 1; i <= NeoXtractor.Core.Archives.BatchExport.MaxJobs; i++)
        {
            _jobs.Items.Add(new OptionItem(i == 1 ? "1 (serial)" : i.ToString(), i));
        }
        row.Children.Add(_jobs);
        return Group("Batch export", row);
    }

    private Control BuildImageGroup()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(_texturesToPng);
        panel.Children.Add(HintText(
            "Convert DDS, PSD, PVR, KTX, KTX_LOW, ASTC and CompBlks textures to PNG. "
            + "Leave unchecked to keep original formats. Raw exports are always unchanged."));
        return Group("Image Settings", panel);
    }

    private Control BuildAudioGroup()
    {
        var panel = new StackPanel { Spacing = 6 };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Label("Audio export:"));
        _audioCombo.Items.Add(new OptionItem("Keep original", "origin"));
        _audioCombo.Items.Add(new OptionItem("Decode to playable audio", "decoded"));
        _audioCombo.Items.Add(new OptionItem("Ogg Vorbis (.ogg)", "ogg"));
        _audioCombo.SelectionChanged += (_, _) => UpdateAudioWarning();
        row.Children.Add(_audioCombo);
        panel.Children.Add(row);

        panel.Children.Add(HintText(
            "Decode exports supported Wwise and FMOD tracks as WAV, Ogg Vorbis or Opus, "
            + "according to the source codec."));

        _audioWarning.Text =
            "Ogg export requires Vorbis tracks.";
        _audioWarning.Foreground = new SolidColorBrush(Color.Parse("#e6a23c"));
        _audioWarning.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(_audioWarning);

        _dedupeCheck.Content = "List each audio file only once";
        _dedupeCheck.IsChecked = true;
        panel.Children.Add(_dedupeCheck);

        panel.Children.Add(HintText(
            "On: audio repeated across several banks (or also stored as a "
            + "standalone .wem) is listed once, so the export has no duplicates. "
            + "Off: every reference is listed and exported separately. Takes "
            + "effect the next time a package is opened."));

        return Group("Audio Settings", panel);
    }

    private Control BuildMeshGroup()
    {
        var panel = new StackPanel { Spacing = 8 };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        row.Children.Add(Label("Default mesh format:"));
        _meshFormatCombo.Items.Add(new OptionItem("Keep origin", "original"));
        foreach (var format in MeshConverter.Formats)
        {
            _meshFormatCombo.Items.Add(new OptionItem(
                $"{format.Name} (*{format.Extension})", format.Key));
        }
        _meshFormatCombo.Width = 300;
        Grid.SetColumn(_meshFormatCombo, 1);
        row.Children.Add(_meshFormatCombo);
        panel.Children.Add(row);

        panel.Children.Add(HintText(
            "Pre-selected when the mesh viewer opens; you can still switch format "
            + "in its Export row before saving."));
        return Group("Mesh Settings", panel);
    }

    private Control BuildVideoGroup()
    {
        var panel = new StackPanel { Spacing = 6 };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Label("NBS video export:"));
        _nbsCombo.Items.Add(new OptionItem("Keep original (.nbs)", "origin"));
        _nbsCombo.Items.Add(new OptionItem("Matroska (.mkv)", "mkv"));
        _nbsCombo.Items.Add(new OptionItem("Raw IVF (.ivf)", "ivf"));
        _nbsCombo.SelectionChanged += (_, _) => UpdateNbsWarning();
        row.Children.Add(_nbsCombo);
        panel.Children.Add(row);

        panel.Children.Add(HintText(
            "Keep original stores the .nbs archive unchanged. Matroska packs the "
            + "VP9 frames and the MP3 track into one playable file without re-encoding."));

        _nbsWarning.Text =
            "IVF has no audio track, so exported videos will be silent. Choose "
            + "Matroska (.mkv) to keep the sound.";
        _nbsWarning.Foreground = new SolidColorBrush(Color.Parse("#e6a23c"));
        _nbsWarning.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(_nbsWarning);

        return Group("Video Settings", panel);
    }

    private void UpdateThemeDescription()
    {
        if (_themeCombo.SelectedItem is not OptionItem { Value: string themeId })
        {
            _themeDescription.Text = "Use the system's default theme";
            return;
        }
        var description = _themeManager.GetThemeInfo(themeId)?.Description;
        _themeDescription.Text = string.IsNullOrEmpty(description)
            ? "No description available"
            : description;
    }

    private void UpdateCurrentBackend()
    {
        var display = (_backendCombo.SelectedItem as OptionItem)?.Display ?? "Auto";
        _currentBackend.Text = $"Saved preference: {display}";
    }

    private void UpdateAudioWarning() =>
        _audioWarning.IsVisible = (_audioCombo.SelectedItem as OptionItem)?.Value as string == "ogg";

    private void UpdateNbsWarning() =>
        _nbsWarning.IsVisible = (_nbsCombo.SelectedItem as OptionItem)?.Value as string == "ivf";

    private void LoadSettings()
    {
        var storedTheme = _settings.GetString("appearance.theme", "system");
        _initialTheme = string.IsNullOrEmpty(storedTheme) ? "system" : storedTheme;
        if (_initialTheme == "system")
        {
            SelectByValue(_themeCombo, null);
        }
        else if (!TrySelectByValue(_themeCombo, _initialTheme))
        {
            SelectByValue(_themeCombo, null);
        }
        UpdateThemeDescription();

        SelectByValue(_backendCombo, _settings.Get("graphics.backend", GraphicsBackend.Auto));
        UpdateCurrentBackend();

        SelectByValue(_msaaCombo, _settings.Get("graphics.msaa", 4));

        SelectByValue(_meshFormatCombo, _settings.GetString("export.mesh_format", "original"));

        _texturesToPng.IsChecked = _settings.Get("export.textures_to_png", false);
        SelectByValue(_jobs, _settings.Get("export.jobs", 0));
        SelectByValue(_audioCombo, _settings.GetString("audio.wwise_export", "origin"));
        UpdateAudioWarning();

        _dedupeCheck.IsChecked = _settings.Get("audio.wwise_dedupe_media", true);

        SelectByValue(_nbsCombo, _settings.GetString("video.nbs_export", "mkv"));
        UpdateNbsWarning();
    }

    private void SaveSettings()
    {
        var themeId = (_themeCombo.SelectedItem as OptionItem)?.Value as string;
        var currentTheme = themeId ?? "system";

        _settings.Set("appearance.theme", currentTheme);
        _settings.Set("graphics.backend",
            (_backendCombo.SelectedItem as OptionItem)?.Value is int backend ? backend : GraphicsBackend.Auto);
        _settings.Set("graphics.msaa",
            (_msaaCombo.SelectedItem as OptionItem)?.Value is int msaa ? msaa : 4);
        _settings.Set("export.mesh_format",
            (_meshFormatCombo.SelectedItem as OptionItem)?.Value as string ?? "original");
        _settings.Set("export.textures_to_png", _texturesToPng.IsChecked == true);
        _settings.Set("export.jobs", (_jobs.SelectedItem as OptionItem)?.Value is int jobs ? jobs : 0);
        _settings.Set("audio.wwise_export",
            (_audioCombo.SelectedItem as OptionItem)?.Value as string ?? "origin");
        _settings.Set("audio.wwise_dedupe_media", _dedupeCheck.IsChecked == true);
        _settings.Set("video.nbs_export",
            (_nbsCombo.SelectedItem as OptionItem)?.Value as string ?? "mkv");
        _settings.SaveConfig();

        if (!string.Equals(currentTheme, _initialTheme, StringComparison.Ordinal))
        {
            try
            {
                _themeManager.SetTheme(themeId);
            }
            catch (Exception exception)
            {
                Log.Error($"Error applying theme: {exception.Message}");
            }
        }
        _initialTheme = currentTheme;
    }

    private static bool TrySelectByValue(ComboBox combo, object? value)
    {
        foreach (var item in combo.Items)
        {
            if (item is OptionItem option && Equals(option.Value, value))
            {
                combo.SelectedItem = option;
                return true;
            }
        }
        return false;
    }

    private static void SelectByValue(ComboBox combo, object? value)
    {
        if (!TrySelectByValue(combo, value) && combo.ItemCount > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private sealed record OptionItem(string Display, object? Value)
    {
        public override string ToString() => Display;
    }
}

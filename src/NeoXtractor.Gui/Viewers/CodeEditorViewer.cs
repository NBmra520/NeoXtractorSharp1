using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.XmlConverter;
using NeoXtractor.Gui.Theme;
using NeoXtractor.Gui.Viewers.Syntax;

namespace NeoXtractor.Gui.Viewers;

/// <summary>Read-only code viewer (gui/widgets/viewers/code_editor.py).</summary>
public sealed class CodeEditorViewer : ViewerBase
{
    private static Dictionary<string, string>? _extensionMap;
    private static List<string>? _multiPartKeys;

    private readonly TextEditor _editor;
    private readonly TextBlock _cursor = new() { Text = "Line: 1, Column: 1" };
    private readonly ComboBox _language;
    private readonly List<SyntaxLanguage> _languages;
    private string? _currentLanguage;

    public CodeEditorViewer()
    {
        _languages = SyntaxRules.Discover().ToList();

        _editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            WordWrap = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Space Mono,Consolas,monospace"),
            FontSize = 12,
            Background = ThemeBrushes.CodeBackground,
            Foreground = ThemeBrushes.CodeText,
            LineNumbersForeground = ThemeBrushes.CodeLineNumberText,
            Padding = new Thickness(4),
        };
        _editor.Classes.Add("code-viewer");
        _editor.TextArea.Caret.PositionChanged += (_, _) => UpdateCursor();

        _language = new ComboBox
        {
            ItemsSource = _languages,
            MinWidth = 140,
        };
        _language.SelectionChanged += (_, _) =>
        {
            if (_language.SelectedItem is SyntaxLanguage language)
            {
                ApplyLanguage(language.Id);
            }
        };

        var status = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(0, 6, 0, 0),
        };
        status.Children.Add(_cursor);
        var languageLabel = new Label
        {
            Content = "Language:",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        Grid.SetColumn(languageLabel, 2);
        status.Children.Add(languageLabel);
        Grid.SetColumn(_language, 3);
        status.Children.Add(_language);

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(4),
        };
        layout.Children.Add(new Border
        {
            Child = _editor,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Border,
        });
        Grid.SetRow(status, 1);
        layout.Children.Add(status);
        Content = layout;

        // Syntax colours are theme keys, so rebuild the definition when the
        // palette changes instead of re-colouring every token by hand.
        if (ThemeManager.Instance is { } themeManager)
        {
            themeManager.ThemeChanged += (_, _) => ApplyLanguage(_currentLanguage);
        }
    }

    public override string ViewerName => "Code Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string>
    {
        "txt", "h", "json", "py", "xml", "gim", "mtg", "ags", "unknown1",
        // Subtitles and other plain-text formats: without an entry here they
        // fall through to the Hex viewer whenever the Text flag is missing.
        "srt", "ass", "ssa", "vtt", "lrc", "csv",
        "md", "log", "ini", "cfg", "yaml", "yml", "toml",
        "html", "htm", "css", "js", "ts",
    };

    public override bool AllowUnsupportedExtensions => true;

    public override void SetFile(ArchiveEntry entry)
    {
        var data = entry.Data;
        var language = ResolveLanguage(entry.Filename, entry.Extension);
        string text;
        if (data.AsSpan().StartsWith(CustomBinParser.Magic))
        {
            try
            {
                text = CustomBinXmlExporter.Convert(data);
                language = "xml";
            }
            catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or OverflowException or System.Xml.XmlException)
            {
                Log.Warning($"Binary XML preview failed for {entry.Filename}: {e.Message}");
                text = "Binary XML preview failed. Open Hex Viewer to see the original bytes.";
                language = "text";
            }
        }
        else
        {
            text = Encoding.UTF8.GetString(data);
        }
        _editor.Text = text.Replace("\r\n", "\n");

        _currentLanguage = language;
        SelectLanguage(_currentLanguage);
        ApplyLanguage(_currentLanguage);
        UpdateCursor();
    }

    public override void UnloadFile()
    {
        _editor.Text = string.Empty;
        _editor.SyntaxHighlighting = null;
        _currentLanguage = null;
        _cursor.Text = "Line: 1, Column: 1";
    }

    private void ApplyLanguage(string? id)
    {
        _currentLanguage = id;
        if (id is null || string.IsNullOrEmpty(_editor.Text) || SyntaxRules.IsOversized(_editor.Text))
        {
            _editor.SyntaxHighlighting = null;
            return;
        }

        _editor.SyntaxHighlighting = SyntaxRules.Load(id);
    }

    private void SelectLanguage(string id)
    {
        var index = _languages.FindIndex(language =>
            string.Equals(language.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            index = _languages.FindIndex(language =>
                string.Equals(language.Id, "text", StringComparison.OrdinalIgnoreCase));
        }

        // Guard: assigning the same item would re-enter ApplyLanguage needlessly.
        if (index >= 0 && !ReferenceEquals(_language.SelectedItem, _languages[index]))
        {
            _language.SelectedIndex = index;
        }
    }

    private void UpdateCursor()
    {
        var position = _editor.TextArea.Caret.Position;
        _cursor.Text = $"Line: {position.Line}, Column: {position.Column}";
    }

    /// <summary>
    /// Languages whose extension is missing from data/ext_lang_map.json but has
    /// a matching hlsyntax definition (the Python map only lists "pyi", so .py
    /// files would otherwise open as plain text).
    /// </summary>
    private static readonly Dictionary<string, string> LanguageFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["py"] = "python",
        ["pyw"] = "python",
        ["cs"] = "h",
        ["c"] = "h",
        ["cc"] = "h",
        ["cpp"] = "h",
        ["hpp"] = "h",
        ["hxx"] = "h",
        ["js"] = "json",
    };

    /// <summary>Maps a file name/extension to a hlsyntax id via data/ext_lang_map.json.</summary>
    private static string ResolveLanguage(string filename, string extension)
    {
        var map = ExtensionMap;
        var lower = filename.ToLowerInvariant();

        // Keys such as "pvr.meta" span more than one suffix.
        foreach (var key in MultiPartKeys)
        {
            if (lower.EndsWith("." + key, StringComparison.Ordinal))
            {
                return map[key];
            }
        }

        if (map.TryGetValue(extension, out var language))
        {
            return language;
        }

        if (LanguageFallbacks.TryGetValue(extension, out var fallback) &&
            File.Exists(Path.Combine(SyntaxRules.RulesDirectory, fallback + ".json")))
        {
            return fallback;
        }

        return "text";
    }

    private static Dictionary<string, string> ExtensionMap
    {
        get
        {
            if (_extensionMap is not null)
            {
                return _extensionMap;
            }

            var path = Path.Combine(AppContext.BaseDirectory, "data", "ext_lang_map.json");
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                _extensionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() is { } value)
                    {
                        _extensionMap[property.Name] = value;
                    }
                }
            }
            catch (Exception exception)
            {
                Log.Warning($"Extension/language map unavailable: {exception.Message}");
                _extensionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            _multiPartKeys = _extensionMap.Keys
                .Where(key => key.Contains('.'))
                .OrderByDescending(key => key.Length)
                .ToList();
            return _extensionMap;
        }
    }

    private static List<string> MultiPartKeys
    {
        get
        {
            _ = ExtensionMap;
            return _multiPartKeys ?? [];
        }
    }
}

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mapping;

namespace NeoXtractor.Plugin.IdentityV.Ui;

/// <summary>
/// ID5 path mapping dialog (gui/windows/id5_path_mapping_window.py): the two
/// `.thy` name tables used to restore vfs paths and to name Wwise events.
/// </summary>
public sealed class IdentityVPathMappingWindow : Window
{
    private static readonly FilePickerFileType IndexFilter =
        new("Index (*.bin *.json *.gz)") { Patterns = ["*.bin", "*.json", "*.gz"] };

    private static readonly FilePickerFileType ThyFilter =
        new("Name tables (*.thy, *.thx)") { Patterns = ["*.thy", "*.thx"] };

    private readonly IPathMappedArchive? _archive;
    private readonly string? _idxPath;
    private readonly IWwiseMapping? _existingIndex;
    private readonly IGameMappingSupport? _mapping;
    private readonly bool _isWwise;

    private readonly TextBox _indexPathBox = new();
    private readonly TextBox _thyBaseBox = new();
    private readonly TextBox _thyHotBox = new();
    private readonly TextBlock _status = new();
    private readonly Grid _indexRow = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
    private readonly Button _rebuildButton = new() { Content = "Rebuild index..." };

    private IWwiseMapping? _index;
    private int _restored;
    private bool _autoReloaded;

    public IdentityVPathMappingWindow(IPathMappedArchive? archive, string? idxPath, IWwiseMapping? existingIndex)
    {
        _archive = archive;
        _idxPath = idxPath;
        _existingIndex = existingIndex;
        _mapping = archive?.Mapping;
        _index = existingIndex ?? _mapping?.CreateWwiseMapping();
        // Wwise packages are not always named exactly `wwise.idx` (hot-update
        // variants are common), so treat any `*wwise*.idx` as Wwise-scoped.
        var idxName = Path.GetFileNameWithoutExtension(idxPath ?? string.Empty);
        _isWwise = idxName.Contains("wwise", StringComparison.OrdinalIgnoreCase);

        Title = "ID5 Path Mapping";
        Width = 760;
        Height = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ResolveBrush("BackgroundBrush", Brushes.Black);

        var layout = new Grid
        {
            Margin = new Thickness(12),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            RowSpacing = 8,
        };

        var scope = new TextBlock
        {
            Text = _isWwise
                ? "Package: wwise.idx — event / media naming from the two name tables."
                : $"Package: {(idxPath is null ? "none" : Path.GetFileName(idxPath))} — original vfs paths restored from the two name tables.",
            Foreground = ResolveBrush("TextBrush", Brushes.White),
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(scope, 0);
        layout.Children.Add(scope);

        layout.Children.Add(BuildForm());

        _status.Text = "No mapping applied.";
        _status.Foreground = ResolveBrush("TextBrush", Brushes.White);
        _status.TextWrapping = TextWrapping.Wrap;
        Grid.SetRow(_status, 2);
        layout.Children.Add(_status);

        layout.Children.Add(BuildButtons());

        Content = layout;

        Opened += async (_, _) =>
        {
            if (_autoReloaded)
            {
                return;
            }
            _autoReloaded = true;
            if (_isWwise && _index?.BundledIndexPath() is not null)
            {
                await ReloadMappingAsync();
            }
        };
    }

    private Control BuildForm()
    {
        var form = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            ColumnSpacing = 8,
            RowSpacing = 6,
        };

        // Wwise packages pick the event hash index; every other package picks
        // the NXTR path index used to restore the original vfs paths.
        _indexPathBox.Text = (_isWwise
            ? _index?.BundledIndexPath()
            : _mapping?.BundledPathIndexPath()) ?? string.Empty;
        _indexPathBox.PlaceholderText = _isWwise
            ? "Bundled hash index (id5mapping/wwise/wwise_event_hash_index.bin)"
            : "Bundled path index (id5mapping/paths/path_index.bin)";
        var indexLabel = new TextBlock
        {
            Text = _isWwise ? "Event hash index" : "Path index",
            Foreground = ResolveBrush("TextBrush", Brushes.White),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var indexBrowse = BuildBrowseRow(_indexPathBox, "Open event hash index", IndexFilter);
        _indexRow.Children.Add(indexLabel);
        Grid.SetColumn(indexBrowse, 1);
        _indexRow.Children.Add(indexBrowse);
        // The picker is always shown; only the target index changes with the
        // package type (event hash index for wwise, path index otherwise).
        _indexRow.IsVisible = true;
        Grid.SetRow(_indexRow, 0);
        Grid.SetColumnSpan(_indexRow, 2);
        form.Children.Add(_indexRow);

        _thyBaseBox.PlaceholderText = "base name table, optional (e.g. <root>/thd/wwise.thy)";
        AddFormRow(form, 1, "Name table (base)",
            BuildBrowseRow(_thyBaseBox, "Open name table", ThyFilter));

        _thyHotBox.PlaceholderText =
            "hot-update name table, optional (e.g. <root>/Documents/thd/wwise.thy)";
        AddFormRow(form, 2, "Name table (hot update)",
            BuildBrowseRow(_thyHotBox, "Open name table", ThyFilter));

        try
        {
            var guessed = _mapping?.GuessThyPath(_idxPath ?? string.Empty);
            if (!string.IsNullOrEmpty(guessed))
            {
                var pair = _index?.ThyPair(guessed) ?? [];
                _thyBaseBox.Text = pair.Count > 0 ? pair[0] : guessed;
                if (pair.Count > 1)
                {
                    _thyHotBox.Text = pair[^1];
                }
            }
        }
        catch (Exception)
        {
            // Auto-detection is best effort.
        }

        Grid.SetRow(form, 1);
        return form;
    }

    private static void AddFormRow(Grid grid, int row, string label, Control control)
    {
        var text = new TextBlock
        {
            Text = label,
            Foreground = ResolveBrush("TextBrush", Brushes.White),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetRow(text, row);
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        Grid.SetRow(control, row);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
    }

    private Control BuildBrowseRow(TextBox box, string title, FilePickerFileType filter)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(box);

        var browse = new Button { Content = "Browse...", Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top)
            {
                return;
            }
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = [filter, FilePickerFileTypes.All],
            });
            if (files.Count > 0)
            {
                box.Text = files[0].Path.LocalPath;
            }
        };
        Grid.SetColumn(browse, 1);
        row.Children.Add(browse);
        return row;
    }

    private Control BuildButtons()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };

        var reload = new Button { Content = "Reload", MinWidth = 80 };
        reload.Click += async (_, _) => await ReloadMappingAsync();

        _rebuildButton.MinWidth = 120;
        _rebuildButton.IsVisible = _isWwise;
        _rebuildButton.Click += async (_, _) => await RebuildIndexAsync();

        var ok = new Button { Content = "Ok", MinWidth = 80, IsDefault = true };
        ok.Click += async (_, _) =>
        {
            if (await ReloadMappingAsync())
            {
                Close(true);
            }
        };

        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        cancel.Click += (_, _) => Close(false);

        panel.Children.Add(reload);
        panel.Children.Add(_rebuildButton);
        panel.Children.Add(ok);
        panel.Children.Add(cancel);

        Grid.SetRow(panel, 4);
        return panel;
    }

    public IWwiseMapping? Index => _index;

    private List<string> SelectedThyPaths()
    {
        var paths = new List<string>();
        var basePath = _thyBaseBox.Text?.Trim();
        if (!string.IsNullOrEmpty(basePath))
        {
            paths.Add(basePath);
        }
        var hotPath = _thyHotBox.Text?.Trim();
        if (!string.IsNullOrEmpty(hotPath))
        {
            paths.Add(hotPath);
        }
        return paths;
    }

    private async Task<bool> ReloadMappingAsync() =>
        _isWwise ? await BuildWwiseMappingAsync() : await ApplyPathRestoreAsync();

    private async Task<bool> ApplyPathRestoreAsync()
    {
        if (_archive is null)
        {
            await ShowErrorAsync("Open an IDX package first.");
            return false;
        }

        var started = Stopwatch.StartNew();
        var thyPaths = SelectedThyPaths();
        if (thyPaths.Count == 0)
        {
            thyPaths = _mapping?.FindNameTables(_idxPath ?? string.Empty, requireItemTable: true).ToList() ?? [];
        }
        if (thyPaths.Count == 0)
        {
            await ShowErrorAsync(
                "No .thy or .thx name table was selected and none was found next to the package.");
            return false;
        }
        foreach (var thyPath in thyPaths)
        {
            if (!File.Exists(thyPath))
            {
                await ShowErrorAsync($"Name table not found: {thyPath}");
                return false;
            }
            var thh = Path.ChangeExtension(thyPath, ".thh");
            if (!File.Exists(thh))
            {
                await ShowErrorAsync(
                    $"Missing {Path.GetFileName(thh)} next to {Path.GetFileName(thyPath)}; "
                    + "the name table needs its .thh companion in the same folder.");
                return false;
            }
        }

        var pathIndex = _indexPathBox.Text?.Trim();
        if (!string.IsNullOrEmpty(pathIndex) && !File.Exists(pathIndex))
        {
            await ShowErrorAsync($"Path index not found: {pathIndex}");
            return false;
        }

        try
        {
            var archive = _archive;
            var selectedThy = thyPaths;
            var selectedIndex = string.IsNullOrEmpty(pathIndex) ? null : pathIndex;
            _restored = await Task.Run(() => archive.ApplyPathMapping(selectedThy, selectedIndex));
        }
        catch (Exception exception)
        {
            await ShowErrorAsync($"Failed to restore paths: {exception.Message}");
            return false;
        }

        // Re-running with the same tables renames nothing, because the rows
        // already carry those paths. Report that separately from a real miss.
        var alreadyNamed = Enumerable.Range(0, _archive.FileCount).Select(_archive.GetEntryInfo).Count(
            record => !string.IsNullOrEmpty(record.Filename)
                      && record.Filename != record.IndexHash);
        _status.Text = _restored > 0
            ? $"Restored {_restored}/{_archive.FileCount} entry paths from {thyPaths.Count} name table(s)."
            : alreadyNamed > 0
                ? $"No changes: {alreadyNamed} of {_archive.FileCount} entries already use paths from these tables."
                : $"Restored 0/{_archive.FileCount} paths from {thyPaths.Count} name table(s); "
                  + "the tables did not match any entry in this package.";
        Log.Info($"ID5 path mapping: {_restored}/{_archive.FileCount} entries from {thyPaths.Count} table(s) in {started.Elapsed.TotalMilliseconds:F1} ms");
        return true;
    }

    private async Task<bool> BuildWwiseMappingAsync()
    {
        var started = Stopwatch.StartNew();
        var index = _index
            ?? throw new InvalidOperationException("No game mapping is registered for this package.");
        var mappingPath = _indexPathBox.Text?.Trim() ?? string.Empty;
        var thyPaths = SelectedThyPaths();
        var archive = _archive;
        var idxPath = _idxPath;

        (int Mounted, bool BundledMissing) result;
        try
        {
            result = await Task.Run(() =>
            {
                if (mappingPath.Length > 0)
                {
                    index.LoadIndex(mappingPath);
                }
                else if (index.LoadBundledIndex() == 0)
                {
                    return (0, true);
                }

                if (thyPaths.Count > 0)
                {
                    index.LoadThyFiles(thyPaths);
                }
                else
                {
                    index.AutodetectThy(idxPath);
                }

                var mounted = archive is not null ? index.MountArchiveBanks(archive) : 0;
                return (mounted, false);
            });
        }
        catch (Exception exception)
        {
            await ShowErrorAsync($"Failed to build mapping: {exception.Message}");
            return false;
        }

        if (result.BundledMissing)
        {
            await ShowErrorAsync(
                "Bundled event hash index not found. Select an index file or use Rebuild index.");
            return false;
        }

        var mounted = result.Mounted;
        _index = index;
        _status.Text =
            $"Event name hashes {index.NameCount}; events mounted from this package {mounted}, "
            + $"media short IDs {index.ShortIdEventCount}, "
            + $"package entries mapped {index.Md5EventCount}, "
            + $"name table keys {index.ThyKeyCount}."
            + (string.IsNullOrEmpty(index.ThyPath)
                ? " Warning: wwise.thy not found, external wem cannot be resolved."
                : string.Empty);
        Log.Info($"ID5 event mapping: {index.NameCount} name hashes, {mounted} mounted, {index.ShortIdEventCount} media in {started.Elapsed.TotalMilliseconds:F1} ms");
        return true;
    }

    private async Task RebuildIndexAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var eventsFiles = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select the event name list",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Event List (*.py *.json)") { Patterns = ["*.py", "*.json"] },
                FilePickerFileTypes.All,
            ],
        });
        if (eventsFiles.Count == 0)
        {
            return;
        }
        var eventsPath = eventsFiles[0].Path.LocalPath;

        var defaultOut = Path.Combine(
            AppContext.BaseDirectory, "id5mapping", "wwise",
            _index?.IndexFileName ?? "wwise_event_hash_index.bin");
        var target = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save event hash index",
            SuggestedFileName = Path.GetFileName(defaultOut),
            DefaultExtension = "bin",
            ShowOverwritePrompt = true,
            FileTypeChoices = [IndexFilter, FilePickerFileTypes.All],
        });
        if (target is null)
        {
            return;
        }
        var outPath = target.Path.LocalPath;

        try
        {
            var rebuild = _index
                ?? throw new InvalidOperationException("No game mapping is registered for this package.");
            var events = await Task.Run(() => rebuild.BuildAndSaveIndex(eventsPath, outPath));

            _indexPathBox.Text = outPath;
            _status.Text = $"Hash index written to {outPath}: {events} events.";
        }
        catch (Exception exception)
        {
            await ShowErrorAsync($"Failed to rebuild index: {exception.Message}");
            return;
        }

        _existingIndex?.InvalidateHashIndex();
        _index?.InvalidateHashIndex();
        await BuildWwiseMappingAsync();
    }

    private Task ShowErrorAsync(string message)
    {
        _status.Text = message;
        return Task.CompletedTask;
    }

    /// <summary>Looks a themed brush up so the dialog follows the host theme.</summary>
    private static IBrush ResolveBrush(string key, IBrush fallback) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is IBrush brush
            ? brush
            : fallback;
}

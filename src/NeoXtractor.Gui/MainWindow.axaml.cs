using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Gui.Abstractions;
using NeoXtractor.Gui.Archives;
using NeoXtractor.Gui.Plugins;
using NeoXtractor.Gui.Filter;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Services;
using NeoXtractor.Gui.Settings;
using NeoXtractor.Gui.Theme;
using NeoXtractor.Gui.Utils;
using NeoXtractor.Gui.Viewers;
using NeoXtractor.Gui.ViewModels;
using NeoXtractor.Gui.Views;

namespace NeoXtractor.Gui;

public partial class MainWindow : Window
{
    private readonly SettingsManager _settings = null!;
    private readonly ConfigManager _configManager = null!;
    private readonly ThemeManager _theme = null!;
    private readonly ArchiveListViewModel _entries = new();
    private readonly ViewerWindows _viewerWindows = new();
    private bool _updatingTree;
    private ArchiveSession? _session;
    private Task _archiveOperation = Task.CompletedTask;
    private Task _archiveUnloadTask = Task.CompletedTask;
    private bool _scanningFilter;
    private int _filterVersion;
    private bool _closingRequested;
    private bool _closeApproved;

    private IArchiveReader? CurrentArchive => _session?.Reader;
    private bool IsArchiveBusy =>
        _closingRequested || _closeApproved || _loading || _scanningFilter || _exportProgress.IsActive ||
        !_archiveOperation.IsCompleted || !_archiveUnloadTask.IsCompleted;

    private GameConfig? _config;
    private IWwiseMapping? _wwiseIndex;
    private bool _loading;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _exportCancellation;
    private bool _listLocked;
    private bool _suppressConfigChange;
    private readonly ArchiveExportProgress _exportProgress;
    private EntryRow? _currentRow;
    private CancellationTokenSource? _previewLoadCancellation;
    private HashSet<ArchiveEntry> _bipedHeadEntries = new(ReferenceEqualityComparer.Instance);

    public MainWindow()
    {
        InitializeComponent();
        _exportProgress = new ArchiveExportProgress(ExportProgressPanel, ExportProgressBar, ExportProgressText);
        _entries.FiltersChanged += OnFiltersChanged;
        DataContext = _entries;
    }

    public MainWindow(SettingsManager settings, ConfigManager configManager, ThemeManager theme)
        : this()
    {
        _settings = settings;
        _configManager = configManager;
        _theme = theme;

        BuildToolsMenu();
        RefreshConfigList();
        WireEvents();
    }

    private void WireEvents()
    {
        ActiveConfigComboBox.SelectionChanged += OnConfigChanged;
        NpkFileListBox.SelectionChanged += OnSelectionChanged;
        NpkFileListBox.DoubleTapped += OnListDoubleTapped;
        NpkFileListBox.KeyDown += OnListKeyDown;
        NpkFileListBox.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);

        CancelButton.Click += (_, _) =>
        {
            if (_loadCancellation is { } cancellation)
            {
                CancelButton.IsEnabled = false;
                LoadProgressText.Text = "Cancelling…";
                cancellation.Cancel();
            }
            else if (_exportCancellation is { } exportCancellation)
            {
                CancelButton.IsEnabled = false;
                _exportProgress.ShowCancelling();
                exportCancellation.Cancel();
            }
        };
        ExtractAllButton.Click += async (_, _) => await ExtractAllAsync(false);
        ExtractFilteredButton.Click += async (_, _) => await ExtractAllAsync(true);
        Preview.ExportRequested += async () =>
        {
            if (_currentRow is { } row && ReferenceEquals(NpkFileListBox.SelectedItem, row))
            {
                await ExtractRowsAsync([row], decoded: true);
            }
        };
        Preview.OpenViewerRequested += async viewerType => await OpenCurrentEntryInViewerAsync(viewerType);
        Closing += OnClosing;
    }

    private void BuildToolsMenu()
    {
        foreach (var viewer in Preview.Viewers)
        {
            var item = new MenuItem { Header = viewer.ViewerName };
            var viewerType = viewer.GetType();
            item.Click += async (_, _) => await OpenCurrentEntryInViewerAsync(viewerType);
            ToolsMenu.Items.Add(item);
        }
        ToolsMenu.Items.Add(new Separator());
        // Hidden until a config whose game plugin provides the dialog is
        // selected; the GUI itself has no built-in path mapping UI.
        var id5 = new MenuItem
        {
            Header = "Path Mapping...",
            IsEnabled = false,
            IsVisible = false,
        };
        id5.Click += async (_, _) =>
        {
            if (IsArchiveBusy)
            {
                return;
            }

            try
            {
                await (_archiveOperation = OpenId5WindowAsync());
            }
            catch (Exception exception)
            {
                Log.Error($"Path mapping failed: {exception.Message}");
                if (!_closingRequested)
                {
                    await WindowDialogs.ShowMessageAsync(this, "ID5 Path Mapping", exception.Message, okOnly: true);
                }
            }
            if (!_closingRequested)
            {
                RefreshVisibleRows();
            }
        };
        ToolsMenu.Items.Add(id5);
    }

    private void RefreshConfigList()
    {
        // Keep the generic config as the first entry: the combo box maps its
        // selection by index into Configs, so the list itself has to be ordered
        // rather than just selecting a different row.
        var configs = _configManager.Configs;
        var genericIndex = configs.FindIndex(
            config => string.Equals(config.GameId, "generic", StringComparison.OrdinalIgnoreCase));
        if (genericIndex > 0)
        {
            var generic = configs[genericIndex];
            configs.RemoveAt(genericIndex);
            configs.Insert(0, generic);
        }

        _suppressConfigChange = true;
        ActiveConfigComboBox.Items.Clear();
        foreach (var config in _configManager.Configs)
        {
            ActiveConfigComboBox.Items.Add(config.Name);
        }
        if (ActiveConfigComboBox.ItemCount > 0)
        {
            // Start on the generic config: a fresh window should not default to
            // one game's container format just because its id sorts first.
            var generic = _configManager.Configs.FindIndex(
                config => string.Equals(config.GameId, "generic", StringComparison.OrdinalIgnoreCase));
            ActiveConfigComboBox.SelectedIndex = generic >= 0 ? generic : 0;
        }
        _suppressConfigChange = false;
        if (ActiveConfigComboBox.SelectedIndex >= 0)
        {
            _config = _configManager.Configs[ActiveConfigComboBox.SelectedIndex];
            UpdateConfigControls();
        }
    }

    /// <summary>
    /// Shows the path-mapping entry only when the active config's game plugin
    /// actually provides that dialog; the GUI has no built-in mapping UI.
    /// </summary>
    private void UpdateConfigControls()
    {
        var folder = OpensFolder;
        OpenArchiveLabel.Text = folder ? "Open Folder" : "Open";
        ToolTip.SetTip(OpenArchiveButton, folder ? "Open a resource folder (Ctrl+O)" : "Open an archive or media file (Ctrl+O)");

        if (ToolsMenu.Items.Count == 0 || ToolsMenu.Items[^1] is not MenuItem id5)
        {
            return;
        }

        var ui = GameUiExtensions.Find(_config?.GameId) as IGamePathMappingUiExtension;
        var available = ui is not null && _config?.WwiseEventMap == true;
        id5.IsVisible = available;
        id5.IsEnabled = available;
        if (ui is not null)
        {
            id5.Header = ui.PathMappingMenuTitle;
        }
    }

    private async void OnConfigChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigChange || IsArchiveBusy)
        {
            return;
        }
        if (ActiveConfigComboBox.SelectedIndex < 0 ||
            ActiveConfigComboBox.SelectedIndex >= _configManager.Configs.Count)
        {
            return;
        }

        if (CurrentArchive is not null)
        {
            var confirmed = await WindowDialogs.ShowMessageAsync(this,
                "NPK File loaded",
                "Changing the config will unload the NPK file.\nAre you sure you want to continue?",
                okOnly: false);
            if (!confirmed)
            {
                _suppressConfigChange = true;
                ActiveConfigComboBox.SelectedIndex =
                    _configManager.Configs.IndexOf(_config!);
                _suppressConfigChange = false;
                return;
            }
            if (IsArchiveBusy)
            {
                return;
            }

            await UnloadNpkAsync();
        }

        _config = _configManager.Configs[ActiveConfigComboBox.SelectedIndex];
        UpdateConfigControls();
    }

    private bool OpensFolder => _config?.GameId is { Length: > 0 } id &&
        GamePlugins.Get(id) is IFolderArchiveProvider;

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        if (IsArchiveBusy)
        {
            return;
        }

        if (_config is null)
        {
            await WindowDialogs.ShowMessageAsync(this, "No Config Selected",
                "Please select a config before opening a file.", okOnly: true);
            return;
        }
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        if (OpensFolder)
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = "Open Resource Folder", AllowMultiple = false });
            if (folders.Count == 1 && !IsArchiveBusy && OpensFolder && !_closingRequested &&
                folders[0].TryGetLocalPath() is { } folder)
            {
                await (_archiveOperation = LoadArchiveAsync(Path.TrimEndingDirectorySeparator(folder)));
                if (!_closingRequested)
                {
                    RefreshVisibleRows();
                }
            }
            return;
        }

        // Only the selected game's plugin formats are offered, and the generic
        // entry stays first so the dialog never defaults to a game-only format.
        // The game id is ASCII-only; display names may contain CJK text.
        var gameId = _config.GameId;
        var pluginPatterns = ArchiveFactory.PluginFileExtensionsFor(gameId)
            .Select(extension => "*" + extension)
            .ToArray();
        var filters = new List<FilePickerFileType>
        {
            new("Supported Files")
            {
                Patterns = ["*.npk", "*.expk", "*.idx", "*.wpk", "*.bnk", "*.fsb", "*.mp4", .. pluginPatterns],
            },
        };
        if (pluginPatterns.Length > 0)
        {
            filters.Add(new FilePickerFileType($"{(gameId ?? "Plugin")} ({string.Join(' ', pluginPatterns)})")
            {
                Patterns = pluginPatterns,
            });
        }
        filters.Add(new FilePickerFileType("NPK Files (*.npk *.expk)") { Patterns = ["*.npk", "*.expk"] });
        filters.Add(new FilePickerFileType("IDX Files (*.idx)") { Patterns = ["*.idx"] });
        filters.Add(new FilePickerFileType("WPK Files (*.wpk)") { Patterns = ["*.wpk"] });
        filters.Add(new FilePickerFileType("Audio Banks (*.bnk *.fsb)") { Patterns = ["*.bnk", "*.fsb"] });
        filters.Add(new FilePickerFileType("MP4 Video (*.mp4)") { Patterns = ["*.mp4"] });
        filters.Add(FilePickerFileTypes.All);

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Archive or Media",
            AllowMultiple = false,
            FileTypeFilter = filters,
        });
        if (files.Count > 0 && !IsArchiveBusy)
        {
            var path = files[0].Path.LocalPath;
            var extension = Path.GetExtension(path);
            if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                await OpenLocalVideoAsync(path);
                return;
            }
            if (AudioBank.IsBankExtension(extension.TrimStart('.')))
            {
                await OpenAudioBankAsync(path);
                return;
            }

            await (_archiveOperation = LoadArchiveAsync(path));
            if (!_closingRequested)
            {
                RefreshVisibleRows();
            }
        }
    }

    private Task OpenLocalVideoAsync(string path) =>
        _viewerWindows.OpenAsync(new ArchiveEntry { Filename = path }, typeof(VideoViewer),
            ViewerTitle(typeof(VideoViewer)), archive: null, gameId: null, activate: true,
            load: viewer =>
            {
                ((VideoViewer)viewer).OpenLocalMp4(path);
                return Task.CompletedTask;
            });

    private async Task OpenAudioBankAsync(string path)
    {
        try
        {
            var data = await Task.Run(() => SharedFile.ReadAllBytes(path));
            if (_closingRequested)
            {
                return;
            }

            var entry = new ArchiveEntry
            {
                Filename = path,
                Data = data,
                FileLength = (uint)data.Length,
                FileOriginalLength = (uint)data.Length,
                Category = ArchiveEntryCategories.Bank,
                IsLooseFile = true,
            };
            await OpenEntryWithAsync(entry, typeof(AudioBankViewer));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!_closingRequested)
            {
                await WindowDialogs.ShowMessageAsync(this, "Cannot open audio bank", exception.Message, okOnly: true);
            }
        }
    }

    private async Task LoadArchiveAsync(string path)
    {
        using var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        _loading = true;
        await UnloadNpkAsync();
        Title = $"NeoXtractor - {Path.GetFileName(path)}";
        ArchiveNameText.Text = Path.GetFileName(path);
        ToolTip.SetTip(ArchiveNameText, path);
        SetArchiveControlsEnabled(false);
        SetListLocked(true);
        LoadProgressText.Text = "Opening archive…";
        LoadingProgressBar.IsIndeterminate = true;
        LoadingProgressBar.Value = 0;
        LoadProgressPanel.IsVisible = true;
        EntryCountText.IsVisible = false;
        CancelButton.IsEnabled = true;
        CancelButton.IsVisible = true;

        try
        {
            var wwise = _config?.WwiseEventMap == true;
            var gameId = _config?.GameId;
            var reader = await Task.Run(() => ArchiveFactory.Open(
                path,
                _config?.CreateNpkReadOptions(),
                new WpkOpenOptions
                {
                    MergeCounterpart = wwise,
                    // Always name the rows on open: the initial scan only decodes
                    // entries whose name has no extension, and hash-named rows
                    // would otherwise force a full decode of a 200k-row package.
                    RestorePaths = true,
                    GameId = gameId,
                }), cancellation.Token);

            _session = new ArchiveSession(reader, gameId);
            cancellation.Token.ThrowIfCancellationRequested();
            Preview.SetArchive(reader, gameId);

            _entries.SetEntries(reader, _config);
            RefreshVisibleRows();

            var expandWwise = wwise && IsWwiseArchive(path) && reader is IPathMappedArchive;
            var mustDecodeInOrder = !reader.CanDecodeConcurrently;
            var scanRows = _entries.Rows
                .Where(row => mustDecodeInOrder ||
                    ArchiveScan.NeedsInitialScan(row.DisplayName, row.IndexedName, expandWwise) ||
                    _entries.NeedsContentToFilter(row))
                .Select(row => row.Row)
                .ToArray();
            LoadingProgressBar.IsIndeterminate = false;
            LoadingProgressBar.Maximum = Math.Max(1, scanRows.Length);
            var total = scanRows.Length;
            if (total > 0)
            {
                LoadProgressText.Text = $"Scanning entries · 0 / {total:N0}";
                _bipedHeadEntries = await Task.Run(
                    () => ArchiveScan.LoadEntries(reader, scanRows, cancellation.Token, done =>
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (ReferenceEquals(_loadCancellation, cancellation) &&
                                !cancellation.IsCancellationRequested)
                            {
                                LoadingProgressBar.Value = done;
                                LoadProgressText.Text = $"Scanning entries · {done:N0} / {total:N0}";
                            }
                        });
                    }),
                    cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }

            if (expandWwise && reader is IPathMappedArchive idxFile)
            {
                LoadProgressText.Text = "Restoring audio paths…";
                var dedupeMedia = _settings.Get("audio.wwise_dedupe_media", true);
                _wwiseIndex = await Task.Run(
                    () => ArchiveScan.LoadWwiseMapping(idxFile, path, dedupeMedia, cancellation.Token),
                    cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                // Bank payloads and the media they inline are no longer needed
                // once the labels are applied; viewers reload on demand.
                for (var index = 0; index < idxFile.FileCount; index++)
                {
                    if (idxFile.HasEntryData(index) && idxFile.FindEntryById(index) is { IsSynthetic: false })
                    {
                        idxFile.ReleaseEntryData(index);
                    }
                }
                RebuildRows();
            }
            else
            {
                foreach (var row in _entries.Rows)
                {
                    UpdateRowAfterLoad(row.Row);
                }
                RefreshVisibleRows();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Log.Info($"Archive load cancelled: {path}");
        }
        catch (Exception exception)
        {
            Log.Error($"Failed to load archive: {exception.Message}");
            await UnloadNpkAsync();
            if (!_closingRequested)
            {
                await WindowDialogs.ShowMessageAsync(this, "Error", exception.Message, okOnly: true);
            }
        }
        finally
        {
            _loadCancellation = null;
            _loading = false;
            LoadProgressPanel.IsVisible = false;
            CancelButton.IsVisible = false;
            EntryCountText.IsVisible = true;
            SetArchiveControlsEnabled(true);
            SetListLocked(false);
            if (cancellation.IsCancellationRequested)
            {
                await UnloadNpkAsync();
            }
            else if (CurrentArchive is not null)
            {
                ExtractButtonsPanel.IsVisible = true;
                UnloadNpkMenuItem.IsEnabled = true;
                Dispatcher.UIThread.Post(OnFiltersChanged);
            }
        }
    }

    private void UpdateRowAfterLoad(int index)
    {
        if (CurrentArchive is not null)
        {
            _entries.ApplyCachedEntry(index, _config, _wwiseIndex);
        }
    }

    /// <summary>
    /// Payload reload for interactive paths; the read runs off the UI thread and
    /// the row is updated after it completes.
    /// </summary>
    private async Task<ArchiveEntry?> EnsureRowDataAsync(EntryRow? row, CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (row is null || session is null || IsArchiveBusy || !_entries.Contains(row) ||
            cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        if (row.Entry is { DataReleased: false } loaded && loaded.GetLoadError() is null)
        {
            return loaded;
        }
        try
        {
            var (entry, hasBipedHead) = await session.RunAsync((_, _) =>
            {
                var decoded = row.Handle.Decode();
                return (decoded, ArchiveEntryFilter.ContainsBipedHead(decoded.Data));
            }, cancellationToken);
            if (!ReferenceEquals(_session, session) || IsArchiveBusy || !_entries.Contains(row) ||
                cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            if (row.Entry is { DataReleased: false } current && current.GetLoadError() is null)
            {
                return current;
            }

            row.Handle.Publish(entry);
            ApplyReloadedEntry(row, entry, hasBipedHead);
            return entry.GetLoadError() is null ? entry : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested ||
            !ReferenceEquals(_session, session))
        {
            return null;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_session, session) && _entries.Contains(row))
            {
                row.IsError = true;
            }
            Log.Error($"Failed to load entry {row.Row}: {exception.Message}");
            return null;
        }
    }

    private void ApplyReloadedEntry(EntryRow row, ArchiveEntry entry, bool hasBipedHead)
    {
        var previous = row.Entry;
        var wasUnavailable = previous?.GetLoadError() is not null;
        if (previous is not null)
        {
            if (!wasUnavailable && entry.GetLoadError() is null && !string.IsNullOrEmpty(previous.Filename))
            {
                entry.Filename = previous.Filename;
            }

            _bipedHeadEntries.Remove(previous);
        }
        if (hasBipedHead)
        {
            _bipedHeadEntries.Add(entry);
        }

        var previousName = row.DisplayName;
        UpdateRowAfterLoad(row.Row);
        if (!string.Equals(previousName, row.DisplayName, StringComparison.Ordinal) || !_entries.MatchesCurrentFilter(row, hasBipedHead))
        {
            RefreshVisibleRows();
        }
    }

    /// <summary>
    /// Rebuild the row list after the archive changed shape (Wwise bank
    /// expansion adds/removes rows) and re-apply every display name.
    /// </summary>
    private void RebuildRows()
    {
        _entries.SetEntries(CurrentArchive, _config);
        foreach (var row in _entries.Rows)
        {
            UpdateRowAfterLoad(row.Row);
        }
        RefreshVisibleRows();
    }

    private static bool IsWwiseArchive(string? path) =>
        string.Equals(
            Path.GetFileNameWithoutExtension(path ?? string.Empty),
            "wwise",
            StringComparison.OrdinalIgnoreCase);

    private async void OnFiltersChanged()
    {
        _filterVersion++;
        RefreshVisibleRows();
        if (IsArchiveBusy || _session is not { } session)
        {
            return;
        }

        _scanningFilter = true;
        try
        {
            int version;
            do
            {
                version = _filterVersion;
                var indices = _entries.Rows.Where(_entries.NeedsContentToFilter).Select(row => row.Row).ToArray();
                if (indices.Length == 0)
                {
                    return;
                }

                EntryCountText.Text = "Checking matching entries…";
                SetListLocked(true);
                var matches = await session.RunAsync((reader, token) =>
                    ArchiveScan.LoadEntries(reader, indices, token));
                if (!ReferenceEquals(_session, session) || _closingRequested)
                {
                    return;
                }

                _bipedHeadEntries.UnionWith(matches);
                foreach (var index in indices)
                {
                    UpdateRowAfterLoad(index);
                }
            } while (version != _filterVersion);
        }
        catch (OperationCanceledException) when (!ReferenceEquals(_session, session) || _closingRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Error($"Could not inspect entries for filtering: {exception.Message}");
        }
        finally
        {
            _scanningFilter = false;
            if (ReferenceEquals(_session, session) && !_closingRequested)
            {
                if (_listLocked)
                {
                    SetListLocked(false);
                }
                RefreshVisibleRows();
            }
        }
    }

    private void RefreshVisibleRows()
    {
        _entries.Refresh(_bipedHeadEntries);
        UpdateTreeProjection();
    }

    private void UpdateTreeProjection(ArchiveDirectoryRow? anchor = null)
    {
        var previousPrimary = NpkFileListBox.SelectedItem;
        var selected = NpkFileListBox.SelectedItems?.Cast<object>().ToArray() ?? [];
        var rows = _entries.VisibleItems();
        var visible = new HashSet<object>(rows);
        _updatingTree = true;
        try
        {
            NpkFileListBox.ItemsSource = rows;
            NpkFileListBox.SelectedItems!.Clear();
            foreach (var item in selected)
            {
                var current = _entries.RemapSelection(item);
                if (current is not null && visible.Contains(current))
                {
                    NpkFileListBox.SelectedItems.Add(current);
                }
            }
            if (anchor is not null && visible.Contains(anchor) && NpkFileListBox.SelectedItems.Count == 0)
            {
                NpkFileListBox.SelectedItem = anchor;
            }
        }
        finally
        {
            _updatingTree = false;
        }

        var currentPrimary = NpkFileListBox.SelectedItem;
        if (!ReferenceEquals(previousPrimary, currentPrimary))
        {
            _previewLoadCancellation?.Cancel();
        }
        if (!ReferenceEquals(_currentRow, currentPrimary))
        {
            ClearSelectedPreview();
        }
        UpdateEntryCount();

        var scrollTarget = (object?)anchor ?? NpkFileListBox.SelectedItem;
        if (scrollTarget is null && rows.Count > 0)
        {
            scrollTarget = rows[0];
        }
        if (scrollTarget is not null)
        {
            NpkFileListBox.ScrollIntoView(scrollTarget);
        }
    }

    private void ClearSelectedPreview()
    {
        if (_currentRow is not null)
        {
            _currentRow = null;
            Preview.Clear();
        }
    }

    private void OnFolderToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ArchiveDirectoryRow folder })
        {
            SetFolderExpanded(folder, !folder.IsExpanded);
        }
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (NpkFileListBox.SelectedItem is ArchiveDirectoryRow folder && e.Key is Key.Left or Key.Right or Key.Enter)
        {
            SetFolderExpanded(folder, e.Key == Key.Right || (e.Key == Key.Enter && !folder.IsExpanded));
            e.Handled = true;
        }
    }

    private void SetFolderExpanded(ArchiveDirectoryRow folder, bool expanded)
    {
        if (!_listLocked && !IsArchiveBusy && _entries.SetExpanded(folder, expanded))
        {
            UpdateTreeProjection(folder);
        }
    }

    private async void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingTree)
        {
            return;
        }

        UpdateEntryCount();
        _previewLoadCancellation?.Cancel();
        if (_listLocked || IsArchiveBusy)
        {
            return;
        }
        if (NpkFileListBox.SelectedItem is not EntryRow row)
        {
            ClearSelectedPreview();
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _previewLoadCancellation = cancellation;
        _currentRow = row;
        Preview.ShowPendingEntry(row.DisplayName);
        try
        {
            var entry = await EnsureRowDataAsync(row, cancellation.Token);
            if (cancellation.IsCancellationRequested || IsArchiveBusy ||
                !ReferenceEquals(NpkFileListBox.SelectedItem, row))
            {
                return;
            }
            if (entry is null)
            {
                Preview.ShowUnavailable();
                return;
            }
            await Preview.SetFileAsync(entry, row.DisplayName);
        }
        finally
        {
            if (ReferenceEquals(_previewLoadCancellation, cancellation))
            {
                _previewLoadCancellation = null;
            }
        }
    }

    private async void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_listLocked || IsArchiveBusy)
        {
            return;
        }

        var source = e.Source as Visual;
        if ((source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>())?.DataContext is ArchiveDirectoryRow folder)
        {
            if (source is not Button && source?.FindAncestorOfType<Button>() is null)
            {
                SetFolderExpanded(folder, !folder.IsExpanded);
                e.Handled = true;
            }
            return;
        }

        if (NpkFileListBox.SelectedItem is not EntryRow row)
        {
            return;
        }
        var entry = await EnsureRowDataAsync(row);
        if (entry is null || IsArchiveBusy || !ReferenceEquals(NpkFileListBox.SelectedItem, row))
        {
            return;
        }
        var isText = entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Text);
        var viewer = Preview.Viewers[
            Math.Max(0, ViewerRegistry.FindBestViewerIndex(
                Preview.Viewers, entry.Extension, isText))];
        await OpenEntryWithAsync(entry, viewer.GetType());
    }

    private void OnListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_listLocked || IsArchiveBusy || !e.GetCurrentPoint(NpkFileListBox).Properties.IsRightButtonPressed)
        {
            return;
        }

        var source = e.Source as Visual;
        var item = source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>();
        if (item?.DataContext is not (EntryRow or ArchiveDirectoryRow))
        {
            return;
        }
        var clicked = item.DataContext;
        if (!NpkFileListBox.SelectedItems!.Contains(clicked))
        {
            NpkFileListBox.SelectedItems.Clear();
            NpkFileListBox.SelectedItems.Add(clicked);
        }
        ShowContextMenu();
    }

    private void ShowContextMenu()
    {
        var selection = NpkFileListBox.SelectedItems?.Cast<object>().ToArray() ?? [];
        var rows = _entries.SelectedFiles(selection);
        if (rows.Count == 0)
        {
            return;
        }

        var menu = new ContextMenu();
        var extract = new MenuItem { Header = "Extract" };
        extract.Click += async (_, _) => await ExtractRowsAsync(rows, decoded: true);
        menu.Items.Add(extract);

        if (rows.Any(row => row.Entry is null or { HasDecodedView: true }))
        {
            var raw = new MenuItem { Header = "Extract Raw" };
            raw.Click += async (_, _) => await ExtractRowsAsync(rows, decoded: false);
            menu.Items.Add(raw);
        }

        if (rows.Any(IsAudioRow))
        {
            var audio = new MenuItem { Header = "Extract Audio (transcode)" };
            audio.Click += async (_, _) => await ExtractRowsAsync(rows, decoded: true, transcodeAudio: true);
            menu.Items.Add(audio);
        }

        if (rows.Any(IsNbsRow))
        {
            var video = new MenuItem { Header = "Extract Video" };
            video.Click += async (_, _) => await ExtractNbsAsync(rows, "mkv");
            menu.Items.Add(video);
            var mp3 = new MenuItem { Header = "Extract Audio (MP3)" };
            mp3.Click += async (_, _) => await ExtractNbsAsync(rows, "mp3");
            menu.Items.Add(mp3);
        }

        var files = selection.OfType<EntryRow>().ToList();
        if (files.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var viewer in Preview.Viewers)
            {
                var viewerType = viewer.GetType();
                var item = new MenuItem { Header = "Open in " + viewer.ViewerName };
                item.Click += async (_, _) =>
                {
                    foreach (var row in files)
                    {
                        if (IsArchiveBusy)
                        {
                            return;
                        }

                        var entry = await EnsureRowDataAsync(row);
                        if (entry is not null && !IsArchiveBusy)
                        {
                            await OpenEntryWithAsync(entry, viewerType, activate: false);
                        }
                    }
                    _viewerWindows.Activate(viewerType);
                };
                menu.Items.Add(item);
            }
        }

        if (selection is [EntryRow file])
        {
            menu.Items.Add(new Separator());
            var rename = new MenuItem { Header = "Rename" };
            rename.Click += async (_, _) => await RenameAsync(file);
            menu.Items.Add(rename);
        }

        menu.Open(NpkFileListBox);
    }

    private async Task OpenCurrentEntryInViewerAsync(Type viewerType)
    {
        if (!IsArchiveBusy && NpkFileListBox.SelectedItem is EntryRow row)
        {
            var entry = await EnsureRowDataAsync(row);
            if (entry is not null && !IsArchiveBusy && ReferenceEquals(NpkFileListBox.SelectedItem, row))
            {
                await OpenEntryWithAsync(entry, viewerType);
            }
        }
    }

    private Task OpenEntryWithAsync(ArchiveEntry entry, Type viewerType, bool activate = true) =>
        _viewerWindows.OpenAsync(entry, viewerType, ViewerTitle(viewerType), CurrentArchive, _session?.GameId ?? _config?.GameId, activate);

    private string ViewerTitle(Type viewerType) =>
        Preview.Viewers.FirstOrDefault(viewer => viewer.GetType() == viewerType)?.ViewerName
        ?? viewerType.Name;

    private async Task RenameAsync(EntryRow row)
    {
        var entry = await EnsureRowDataAsync(row);
        if (entry is null)
        {
            return;
        }

        var name = await WindowDialogs.PromptAsync(this, "Rename", "New file name:", entry.Filename);
        if (string.IsNullOrWhiteSpace(name) || IsArchiveBusy || !_entries.Contains(row))
        {
            return;
        }
        entry.Filename = name;
        row.DisplayName = NpkUtil.GetFilenameInConfig(_config, row.Handle.Info, entry);
        if (ReferenceEquals(_currentRow, row))
        {
            Preview.UpdateEntryName(row.DisplayName);
        }
        RefreshVisibleRows();
    }

    private async Task ExtractAllAsync(bool visibleOnly)
    {
        var rows = (visibleOnly ? _entries.Matches : _entries.Rows).ToList();
        await ExtractRowsAsync(rows, decoded: true);
    }

    private Task ExtractRowsAsync(List<EntryRow> rows, bool decoded, bool transcodeAudio = false)
    {
        var configured = _settings.GetString("audio.wwise_export", "origin");
        var audioTarget = transcodeAudio ? "decoded" : configured;
        if (transcodeAudio)
        {
            rows = rows.Where(IsAudioRow).ToList();
        }
        var videoTarget = _settings.GetString("video.nbs_export", "mkv");
        var title = transcodeAudio
            ? "Converting audio…"
            : decoded ? "Extracting files…" : "Extracting raw files…";
        return ExportWithPickerAsync(rows, new ArchiveExportOptions(decoded, audioTarget, videoTarget)
        {
            TexturesToPng = _settings.Get("export.textures_to_png", false),
        }, title);
    }

    private static bool IsAudioRow(EntryRow row)
    {
        return IsAudioExtension(row.Entry?.Extension ?? Path.GetExtension(row.DisplayName).TrimStart('.')) ||
            (row.Entry is null && IsAudioExtension(Path.GetExtension(row.IndexedName).TrimStart('.')));
    }

    private static bool IsAudioExtension(string extension) =>
        extension.Equals("wem", StringComparison.OrdinalIgnoreCase) || AudioBank.IsBankExtension(extension);

    private Task ExtractNbsAsync(List<EntryRow> rows, string kind) =>
        ExportWithPickerAsync(rows.Where(IsNbsRow).ToList(),
            new ArchiveExportOptions(true, "origin", "origin") { NbsOnlyTarget = kind },
            "Exporting video…");

    private static bool IsNbsRow(EntryRow row) =>
        string.Equals(row.Entry?.Extension, "nbs", StringComparison.OrdinalIgnoreCase) ||
        row.DisplayName.EndsWith(".nbs", StringComparison.OrdinalIgnoreCase) ||
        row.IndexedName.EndsWith(".nbs", StringComparison.OrdinalIgnoreCase);

    private async Task ExportWithPickerAsync(List<EntryRow> rows, ArchiveExportOptions options, string title)
    {
        if (rows.Count == 0 || IsArchiveBusy || _session is not { } session || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Select Output Folder" });
        if (folders.Count == 0 || IsArchiveBusy || !ReferenceEquals(_session, session))
        {
            return;
        }

        var items = rows.Where(_entries.Contains)
            .Select(row => new ArchiveExportItem(row.Row, row.Handle, row.DisplayName, row.Entry)).ToArray();
        var root = folders[0].Path.LocalPath;
        if (Directory.Exists(session.Reader.FilePath))
        {
            options = options with { SourceFolder = session.Reader.FilePath };
        }
        if (options.SourceFolder is { } source && Path.GetRelativePath(source, root) == ".")
        {
            await WindowDialogs.ShowMessageAsync(this, "Export", "Choose a different folder to avoid overwriting the original resources.", okOnly: true);
            return;
        }

        await (_archiveOperation = RunExportAsync(session, items, root, options, title));
        if (!_closingRequested)
        {
            RefreshVisibleRows();
        }
    }

    private async Task RunExportAsync(
        ArchiveSession session, ArchiveExportItem[] items, string root, ArchiveExportOptions options, string title)
    {
        using var cancellation = new CancellationTokenSource();
        _exportCancellation = cancellation;
        var progress = BeginExport(title, items.Length);
        IReadOnlyList<string> failures;
        try
        {
            var jobs = _settings.Get("export.jobs", 0);
            failures = await session.RunOperationAsync((reader, token) =>
                ArchiveExport.RunAsync(items, root, options with { GameId = session.GameId },
                    reader.CanDecodeConcurrently, jobs, progress, token), cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Log.Info($"Archive export cancelled: {root}");
            return;
        }
        catch (Exception exception)
        {
            Log.Error($"Export could not finish: {exception.Message}");
            failures = [exception.Message];
        }
        finally
        {
            _exportCancellation = null;
            EndExport();
        }

        if (failures.Count > 0 && !_closingRequested)
        {
            var details = string.Join("\n", failures.Take(3));
            await WindowDialogs.ShowMessageAsync(this, "Export failed",
                $"{failures.Count} file(s) or audio track(s) could not be exported.\n{details}", okOnly: true);
        }
    }

    private IProgress<int> BeginExport(string title, int total)
    {
        var progress = _exportProgress.Begin(title, total);
        EntryCountText.IsVisible = false;
        CancelButton.IsEnabled = true;
        CancelButton.IsVisible = true;
        SetArchiveControlsEnabled(false);
        UnloadNpkMenuItem.IsEnabled = false;
        ExtractAllButton.IsEnabled = false;
        ExtractFilteredButton.IsEnabled = false;
        SetListLocked(true);
        return progress;
    }

    private void EndExport()
    {
        _exportProgress.End();
        EntryCountText.IsVisible = true;
        CancelButton.IsVisible = false;
        SetArchiveControlsEnabled(true);
        UnloadNpkMenuItem.IsEnabled = _session is not null;
        ExtractAllButton.IsEnabled = true;
        ExtractFilteredButton.IsEnabled = true;
        SetListLocked(false);
        Dispatcher.UIThread.Post(OnFiltersChanged);
    }

    private void SetArchiveControlsEnabled(bool enabled)
    {
        OpenArchiveButton.IsEnabled = enabled;
        OpenFileMenuItem.IsEnabled = enabled;
        ActiveConfigComboBox.IsEnabled = enabled;
    }

    private void UpdateEntryCount()
    {
        var total = _entries.Rows.Count;
        var matches = _entries.Matches.Count;
        var selected = NpkFileListBox.SelectedItems?.Count ?? 0;
        var count = matches == total ? $"{total:N0} entries" : $"{matches:N0} of {total:N0} entries";
        EntryCountText.Text = selected == 0 ? count : $"{count} · {selected:N0} selected";
    }

    private void SetListLocked(bool locked)
    {
        _listLocked = locked;
        NpkFileListBox.IsHitTestVisible = !locked;
        NpkFileListBox.Opacity = locked ? 0.7 : 1.0;
        Preview.SetActionsEnabled(!locked);
    }

    private async void OnUnloadNpkClick(object? sender, RoutedEventArgs e)
    {
        if (!IsArchiveBusy)
        {
            await UnloadNpkAsync();
        }
    }

    private Task UnloadNpkAsync()
    {
        if (_archiveUnloadTask.IsCompleted)
        {
            _archiveUnloadTask = ResetArchiveAsync();
        }

        return _archiveUnloadTask;
    }

    private async Task ResetArchiveAsync()
    {
        var session = _session;
        _session = null;
        _previewLoadCancellation?.Cancel();
        _bipedHeadEntries.Clear();

        _viewerWindows.CloseAll();

        Preview.Clear();
        Preview.SetArchive(null, null);
        _entries.Reset();
        NpkFileListBox.ItemsSource = Array.Empty<object>();
        UpdateEntryCount();
        _currentRow = null;
        _wwiseIndex = null;
        Title = "NeoXtractor";
        ArchiveNameText.Text = "No archive open";
        ToolTip.SetTip(ArchiveNameText, null);
        UnloadNpkMenuItem.IsEnabled = false;
        ExtractButtonsPanel.IsVisible = false;
        LoadProgressPanel.IsVisible = false;
        EntryCountText.IsVisible = true;
        CancelButton.IsVisible = false;
        SetListLocked(_loading || _closingRequested);

        if (session is not null)
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception exception)
            {
                Log.Error($"Failed to release archive resources: {exception.Message}");
            }
        }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved)
        {
            return;
        }

        e.Cancel = true;
        if (_closingRequested)
        {
            return;
        }

        _closingRequested = true;
        try
        {
            // Let the canceled Closing event finish before issuing the final Close.
            await Task.Yield();
            if (_viewerWindows.HasVisibleWindows &&
                !await WindowDialogs.ShowMessageAsync(this, "Close Viewers",
                    "There are still viewer windows open.\nAre you sure you want to quit?", okOnly: false))
            {
                return;
            }

            _loadCancellation?.Cancel();
            await Task.WhenAny(_archiveOperation);
            await UnloadNpkAsync();
            _configManager.SaveToSettings(_settings);
            _closeApproved = true;
            Close();
        }
        catch (Exception exception)
        {
            Log.Error($"Failed to close the main window: {exception.Message}");
        }
        finally
        {
            _closingRequested = false;
            if (!_closeApproved)
            {
                SetListLocked(_loading || _exportProgress.IsActive);
            }
        }
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings, _theme);
        window.ShowDialog(this);
    }

    private void OnConfigManagerClick(object? sender, RoutedEventArgs e)
    {
        var window = new ConfigManagerWindow(
            _settings,
            _configManager,
            () => CurrentArchive is not null,
            () => _config);
        window.Closed += (_, _) =>
        {
            RefreshConfigList();
            if (_config is not null && ActiveConfigComboBox.ItemCount > 0)
            {
                var index = _configManager.Configs.IndexOf(_config);
                if (index >= 0)
                {
                    _suppressConfigChange = true;
                    ActiveConfigComboBox.SelectedIndex = index;
                    _suppressConfigChange = false;
                }
            }
        };
        window.ShowDialog(this);
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        new AboutWindow().ShowDialog(this);
    }

    private async Task OpenId5WindowAsync()
    {
        if (_config?.WwiseEventMap != true)
        {
            await WindowDialogs.ShowMessageAsync(this, "ID5 Path Mapping",
                "This feature is only available for Identity V configs "
                + "(wwise_event_map enabled).", okOnly: true);
            return;
        }
        // Mirrors the Qt dialog: without an IDX package there is nothing to map,
        // and the event-hash row (with its .bin picker) would stay hidden because
        // the window only treats wwise.idx as Wwise-scoped.
        if (_session is not { Reader: IPathMappedArchive idxFile } session || string.IsNullOrEmpty(idxFile.IndexPath))
        {
            await WindowDialogs.ShowMessageAsync(this, "ID5 Path Mapping",
                "Open an IDX package first.", okOnly: true);
            return;
        }
        if (GameUiExtensions.Find(_config?.GameId) is not IGamePathMappingUiExtension ui)
        {
            await WindowDialogs.ShowMessageAsync(this, "ID5 Path Mapping",
                "This game does not provide a path mapping dialog.", okOnly: true);
            return;
        }

        // The plugin updates the index in place. Finish queued reads before handing it the reader.
        await session.RunAsync(static (_, _) => true);
        if (_closingRequested)
        {
            return;
        }

        if (await ui.ShowPathMappingDialogAsync(this, idxFile, _wwiseIndex) is { } mapping)
        {
            _wwiseIndex = mapping;
        }
        if (CurrentArchive is IPathMappedArchive idx && _wwiseIndex is { } wwiseIndex)
        {
            var dedupeMedia = _settings.Get("audio.wwise_dedupe_media", true);
            var isWwise = IsWwiseArchive(idx.IndexPath);
            await Task.Run(() =>
            {
                // Only `wwise.idx` is expanded into individual media; other
                // packages just get their restored paths labelled.
                if (isWwise)
                {
                    wwiseIndex.ExpandBanks(idx, dedupeMedia);
                }
                wwiseIndex.ApplyBankLabels(idx);
            });
        }

        // Path restoration for non-Wwise packages rewrites the index names in
        // place, so the list must be rebuilt even when no Wwise index exists.
        RebuildRows();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Gui.Views;

namespace NeoXtractor.Gui.Viewers;

public sealed class AudioBankViewer : ViewerBase
{
    private readonly TextBlock _message = new() { Text = "No audio bank loaded." };
    private readonly ListBox _files = new();
    private readonly Button _saveAll = new() { Content = "Export All Tracks", IsEnabled = false };
    private IAudioBank? _bank;
    private ViewerTabWindow? _audioWindow;
    private bool _busy;
    private long _generation;
    private CancellationTokenSource? _export;

    public AudioBankViewer()
    {
        _saveAll.Click += async (_, _) => await SaveAllAsync();
        _files.DoubleTapped += async (_, _) => await OpenSelectedAsync();

        var open = new MenuItem { Header = "Open in Audio Viewer" };
        open.Click += async (_, _) => await OpenSelectedAsync();
        var save = new MenuItem { Header = "Export Track..." };
        save.Click += async (_, _) => await SaveSelectedAsync();
        _files.ContextMenu = new ContextMenu { Items = { open, save } };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(4),
        };
        layout.Children.Add(_message);
        Grid.SetRow(_files, 1);
        layout.Children.Add(_files);
        Grid.SetRow(_saveAll, 2);
        _saveAll.HorizontalAlignment = HorizontalAlignment.Left;
        _saveAll.Margin = new Thickness(0, 8, 0, 0);
        layout.Children.Add(_saveAll);
        Content = layout;
    }

    public override string ViewerName => "Audio Bank Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string> { "bnk", "fsb" };

    public override void SetFile(ArchiveEntry entry)
    {
        UnloadFile();
        ApplyBank(AudioBank.Open(entry.Data, GameId, entry.Filename));
    }

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        var generation = _generation;
        var data = entry.Data;
        var gameId = GameId;
        var filename = entry.Filename;
        try
        {
            var bank = await Task.Run(() => AudioBank.Open(data, gameId, filename));
            if (generation == _generation)
            {
                ApplyBank(bank);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (generation == _generation)
            {
                _message.Text = $"Cannot open audio bank: {exception.Message}";
            }
        }
    }

    private void ApplyBank(IAudioBank bank)
    {
        _bank = bank;
        _files.ItemsSource = bank.Tracks;
        _message.Text = $"{bank.Tracks.Count} tracks";
        _saveAll.IsEnabled = bank.Tracks.Count > 0;
    }

    public override void UnloadFile()
    {
        _generation++;
        _export?.Cancel();
        _bank = null;
        _busy = false;
        _files.ItemsSource = null;
        _message.Text = "No audio bank loaded.";
        _saveAll.IsEnabled = false;
        _audioWindow?.Close();
    }

    private Task OpenSelectedAsync() => UseSelectedAsync(async (track, clip, _) =>
    {
        if (_audioWindow is null)
        {
            var window = new ViewerTabWindow(() => new AudioViewer(), "Audio Viewer");
            window.Closed += (_, _) => _audioWindow = null;
            _audioWindow = window;
        }

        var audioWindow = _audioWindow;
        audioWindow.Show();
        audioWindow.Activate();
        await audioWindow.OpenAsync(new ArchiveEntry
        {
            Filename = $"{track.FileStem}.{clip.Extension}",
            Data = clip.Data,
            Extension = clip.Extension,
            FileLength = (uint)clip.Data.Length,
            FileOriginalLength = (uint)clip.Data.Length,
            State = ArchiveEntryState.Cached,
            IsSynthetic = true,
        }, null);
    });

    private Task SaveSelectedAsync() => UseSelectedAsync(async (track, clip, generation) =>
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Track",
            SuggestedFileName = $"{track.FileStem}.{clip.Extension}",
        });
        if (file is null || generation != _generation)
        {
            return;
        }

        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(clip.Data);
        if (generation == _generation)
        {
            _message.Text = $"Exported {file.Name}";
        }
    });

    private Task UseSelectedAsync(Func<AudioBankTrack, AudioClip, long, Task> action)
    {
        var index = _files.SelectedIndex;
        return index < 0 ? Task.CompletedTask : RunBankActionAsync(async (bank, generation) =>
        {
            var clip = await Task.Run(() => bank.ReadTrack(index));
            if (generation == _generation)
            {
                await action(bank.Tracks[index], clip, generation);
            }
        });
    }

    private Task SaveAllAsync() => RunBankActionAsync(async (bank, generation) =>
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Select Output Folder" });
        if (folders.Count == 0 || generation != _generation)
        {
            return;
        }

        var folder = folders[0].Path.LocalPath;
        var jobs = (Application.Current as App)?.SettingsManager.Get("export.jobs", 0) ?? 0;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var cancellation = new CancellationTokenSource();
        _export = cancellation;
        try
        {
            await Task.Run(() => new BatchExport(jobs).ExportTracksAsync(bank, folder, null, errors.Enqueue, cancellation.Token));
        }
        finally
        {
            if (_export == cancellation)
            {
                _export = null;
            }
        }
        var exported = bank.Tracks.Count - errors.Count;
        if (generation == _generation)
        {
            var summary = $"Exported {exported}/{bank.Tracks.Count} tracks.";
            _message.Text = errors.Count == 0 ? summary : $"{summary} {errors.First()}";
        }
    });

    private async Task RunBankActionAsync(Func<IAudioBank, long, Task> action)
    {
        if (_bank is not { } bank || _busy)
        {
            return;
        }

        var generation = _generation;
        _busy = true;
        _saveAll.IsEnabled = false;
        try
        {
            await action(bank, generation);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (generation == _generation)
            {
                _message.Text = exception.Message;
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                _saveAll.IsEnabled = bank.Tracks.Count > 0;
            }
        }
    }
}

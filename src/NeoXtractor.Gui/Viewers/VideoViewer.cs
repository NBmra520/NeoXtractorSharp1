using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LibVLCSharp.Avalonia;
using LibVLCSharp.Shared;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Video.NewBasis;

namespace NeoXtractor.Gui.Viewers;

/// <summary>Plays MP4 media and remuxed NewBasis video.</summary>
public sealed class VideoViewer : ViewerBase
{
    private readonly TextBlock _info = new() { Text = "No video loaded." };
    private readonly VideoView _videoView = new() { MinHeight = 240 };
    private readonly Button _play = new() { Content = "Play", IsEnabled = false };
    private readonly Button _stop = new() { Content = "Stop", IsEnabled = false };
    private readonly Slider _slider = new() { Minimum = 0, Maximum = 1, IsEnabled = false };
    private readonly TextBlock _time = new() { Text = "0:00 / 0:00" };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 100, Width = 90 };
    private readonly Button _export = new() { Content = "Export MKV...", IsEnabled = false };
    private readonly Button _ivf = new() { Content = "Export IVF...", IsEnabled = false };
    private readonly Button _audio = new() { Content = "Export Audio...", IsEnabled = false };
    private readonly TextBlock _status = new();
    private readonly StackPanel _exports = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        IsVisible = false,
    };
    private readonly DispatcherTimer _timer;
    private NbsVideoData? _video;
    private Media? _media;
    private string? _previewPath;
    private double _duration;
    private bool _suppressSlider;
    private Task _release = Task.CompletedTask;
    private Task? _stopTask;
    private int _loadGeneration;

    public VideoViewer()
    {
        _export.Click += async (_, _) => await ExportAsync("mkv");
        _ivf.Click += async (_, _) => await ExportAsync("ivf");
        _audio.Click += async (_, _) => await ExportAsync("mp3");
        _play.Click += (_, _) => TogglePlay();
        _stop.Click += (_, _) => Stop();
        _volume.ValueChanged += (_, _) => SetVolume();

        _slider.ValueChanged += (_, _) =>
        {
            if (_suppressSlider || _stopTask is not null || MediaPlayer is null)
            {
                return;
            }
            MediaPlayer.Time = (long)(_slider.Value * 1000);
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();

        // A horizontal StackPanel measures its children with infinite width, so
        // the slider would collapse; use a grid column that absorbs the space.
        var controls = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
            ColumnSpacing = 6,
        };
        Grid.SetColumn(_play, 0);
        Grid.SetColumn(_stop, 1);
        Grid.SetColumn(_slider, 2);
        Grid.SetColumn(_time, 3);
        Grid.SetColumn(_volume, 4);
        _time.VerticalAlignment = VerticalAlignment.Center;
        _volume.VerticalAlignment = VerticalAlignment.Center;
        controls.Children.Add(_play);
        controls.Children.Add(_stop);
        controls.Children.Add(_slider);
        controls.Children.Add(_time);
        controls.Children.Add(_volume);

        _exports.Children.Add(_export);
        _exports.Children.Add(_ivf);
        _exports.Children.Add(_audio);

        var layout = new Grid
        {
            Margin = new Thickness(8),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"),
        };
        Grid.SetRow(_info, 0);
        Grid.SetRow(_videoView, 1);
        Grid.SetRow(controls, 2);
        Grid.SetRow(_exports, 3);
        Grid.SetRow(_status, 4);
        controls.Margin = new Thickness(0, 8, 0, 0);
        _exports.Margin = new Thickness(0, 8, 0, 0);
        _status.Margin = new Thickness(0, 8, 0, 0);
        layout.Children.Add(_info);
        layout.Children.Add(_videoView);
        layout.Children.Add(controls);
        layout.Children.Add(_exports);
        layout.Children.Add(_status);
        Content = layout;
    }

    public override string ViewerName => "Video Viewer";

    public override IReadOnlySet<string> AcceptedExtensions { get; } = new HashSet<string> { "nbs", "mp4" };

    private static LibVLC? _sharedLibVlc;
    private MediaPlayer? _mediaPlayer;

    private MediaPlayer? MediaPlayer => _mediaPlayer;

    private bool EnsurePlayer()
    {
        if (_mediaPlayer is not null)
        {
            return true;
        }

        _sharedLibVlc ??= LibVlcProvider.Instance;
        if (_sharedLibVlc is null)
        {
            _status.Text = "LibVLC is not available on this platform. "
                + "Install the VLC runtime to play video.";
            return false;
        }

        var generation = _loadGeneration;
        var player = new MediaPlayer(_sharedLibVlc);
        player.EndReached += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (generation == _loadGeneration && ReferenceEquals(_mediaPlayer, player))
            {
                Stop();
            }
        });
        player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (generation == _loadGeneration && ReferenceEquals(_mediaPlayer, player))
            {
                _timer.Stop();
                _play.Content = "Play";
                _status.Text = "Playback failed: libVLC could not decode this video.";
            }
        });
        _mediaPlayer = player;
        _videoView.MediaPlayer = player;
        SetVolume();
        return true;
    }

    public override void SetFile(ArchiveEntry entry)
    {
        UnloadFile();
        _ = FinishLoadAsync(Prepare(entry), _loadGeneration);
    }

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        var generation = _loadGeneration;
        var prepared = await Task.Run(() => Prepare(entry));
        await FinishLoadAsync(prepared, generation);
    }

    private async Task FinishLoadAsync(PreparedVideo prepared, int generation)
    {
        await _release;
        if (generation != _loadGeneration)
        {
            if (prepared.IsTemporary)
            {
                TryDeleteFile(prepared.Path);
            }
            return;
        }

        try
        {
            ApplyPrepared(prepared);
        }
        catch (Exception exception)
        {
            _status.Text = $"Cannot open video: {exception.Message}";
        }
    }

    internal void OpenLocalMp4(string path)
    {
        UnloadFile();
        _ = FinishLoadAsync(new PreparedVideo(path, IsTemporary: false), _loadGeneration);
    }

    private sealed record PreparedVideo(string Path, bool IsTemporary, NbsVideoData? Nbs = null);

    private static PreparedVideo Prepare(ArchiveEntry entry)
    {
        if (string.Equals(entry.Extension, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            return WritePreviewFile(entry.Data, "mp4");
        }

        if (!string.Equals(entry.Extension, "nbs", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException($"Unsupported video extension: {entry.Extension}.");
        }

        var video = Nbs.Parse(entry.Data);
        // LibVLC uses Matroska for the NBS video and its optional MP3 track.
        return WritePreviewFile(Nbs.ToMkv(video), "mkv", video);
    }

    private static PreparedVideo WritePreviewFile(byte[] bytes, string extension, NbsVideoData? nbs = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"neox_video_{Guid.NewGuid():N}.{extension}");
        try
        {
            File.WriteAllBytes(path, bytes);
            return new PreparedVideo(path, IsTemporary: true, nbs);
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    private void ApplyPrepared(PreparedVideo prepared)
    {
        _video = prepared.Nbs;
        _previewPath = prepared.IsTemporary ? prepared.Path : null;
        _exports.IsVisible = _video is not null;
        if (_video is { } video)
        {
            var audioText = video.Audio is not null
                ? string.Format(CultureInfo.InvariantCulture, "MP3 {0} Hz {1} ch {2:F2} s",
                    video.Audio.SampleRate, video.Audio.Channels, video.Audio.Seconds)
                : "none";
            _info.Text = string.Format(CultureInfo.InvariantCulture,
                "VP9 {0}x{1} | {2} fps | {3} frames | {4:F2} s | Audio: {5}",
                video.Width, video.Height, video.Fps, video.FrameCount,
                video.DurationMs / 1000.0, audioText);
            _status.Text = $"Unpacked {video.FrameCount} frames; previewing as Matroska.";
            _duration = video.DurationMs / 1000.0;
            _export.IsEnabled = true;
            _ivf.IsEnabled = true;
            _audio.IsEnabled = video.Audio is not null;
        }
        else
        {
            _info.Text = "MP4";
        }

        try
        {
            if (!EnsurePlayer())
            {
                DeletePreview();
                return;
            }

            _media = new Media(_sharedLibVlc!, prepared.Path, FromType.FromPath);
            _mediaPlayer!.Media = _media;
            _slider.Maximum = Math.Max(0.001, _duration);
            _time.Text = $"0:00 / {FormatTime(_duration)}";
            _play.IsEnabled = true;
            _stop.IsEnabled = true;
        }
        catch
        {
            UnloadFile();
            throw;
        }
    }

    public override void UnloadFile()
    {
        _loadGeneration++;
        _timer.Stop();
        _play.Content = "Play";
        _slider.IsEnabled = false;
        if (_mediaPlayer is { } player)
        {
            var media = _media;
            var path = _previewPath;
            var stop = _stopTask ?? StopNativeAsync(player);
            _mediaPlayer = null;
            _media = null;
            _previewPath = null;
            _stopTask = null;
            _release = ReleasePlayerAsync(player, media, path, stop);
        }
        else
        {
            DeletePreview();
        }
        _slider.Value = 0;
        _video = null;
        _duration = 0;
        _info.Text = "No video loaded.";
        _status.Text = string.Empty;
        _time.Text = "0:00 / 0:00";
        _play.IsEnabled = false;
        _stop.IsEnabled = false;
        _slider.IsEnabled = false;
        _exports.IsVisible = false;
        _export.IsEnabled = false;
        _ivf.IsEnabled = false;
        _audio.IsEnabled = false;
    }

    private void TogglePlay()
    {
        if (_mediaPlayer is null || _media is null || _stopTask is { IsCompleted: false })
        {
            return;
        }

        try
        {
            _stopTask = null;
            SetVolume();
            if (_mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Pause();
                _play.Content = "Play";
                _timer.Stop();
                return;
            }
            if (!_mediaPlayer.Play())
            {
                _status.Text = "Playback failed: libVLC could not start this stream.";
                return;
            }
            _play.Content = "Pause";
            _timer.Start();
        }
        catch (Exception exception)
        {
            _status.Text = $"Playback failed: {exception.Message}";
        }
    }

    private void Stop()
    {
        if (_mediaPlayer is not { } player || _stopTask is not null)
        {
            return;
        }

        _timer.Stop();
        _play.Content = "Play";
        _play.IsEnabled = _stop.IsEnabled = _slider.IsEnabled = false;
        _stopTask = StopNativeAsync(player);
        _slider.Value = 0;
        _time.Text = $"0:00 / {FormatTime(_duration)}";
        _ = EnableReplayAsync(player, _stopTask);
    }

    private async Task EnableReplayAsync(MediaPlayer player, Task stop)
    {
        await stop;
        if (ReferenceEquals(player, _mediaPlayer) && ReferenceEquals(stop, _stopTask))
        {
            _play.IsEnabled = _stop.IsEnabled = true;
        }
    }

    // LibVLC joins its video output during Stop. The native window still needs
    // the Avalonia message loop while the output thread is shutting down.
    private static async Task StopNativeAsync(MediaPlayer player)
    {
        try
        {
            await Task.Run(player.Stop);
        }
        catch (Exception exception)
        {
            NeoXtractor.Core.Infrastructure.Log.Warning($"Video stop failed: {exception.Message}");
        }
    }

    private async Task ReleasePlayerAsync(MediaPlayer player, Media? media, string? path, Task stop)
    {
        try
        {
            await stop;
            try
            {
                _videoView.MediaPlayer = null;
            }
            finally
            {
                await Task.Run(() =>
                {
                    using (media)
                    {
                        player.Dispose();
                    }
                });
            }
        }
        catch (Exception exception)
        {
            NeoXtractor.Core.Infrastructure.Log.Warning($"Video cleanup failed: {exception.Message}");
        }
        finally
        {
            if (path is not null)
            {
                TryDeleteFile(path);
            }
        }
    }

    private void Tick()
    {
        if (_mediaPlayer is null || _stopTask is not null)
        {
            return;
        }

        var length = MediaPlayerLength();
        if (length > 0)
        {
            _duration = length / 1000.0;
        }

        var position = Math.Max(0, _mediaPlayer.Time) / 1000.0;
        _suppressSlider = true;
        _slider.Maximum = Math.Max(0.001, _duration);
        _slider.Value = Math.Min(position, _duration);
        _suppressSlider = false;
        _slider.IsEnabled = _duration > 0 && _mediaPlayer.IsSeekable;
        _time.Text = $"{FormatTime(position)} / {FormatTime(_duration)}";
    }

    private double MediaPlayerLength()
    {
        try
        {
            return _mediaPlayer?.Length ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private void SetVolume()
    {
        if (_mediaPlayer is null || _stopTask is not null)
        {
            return;
        }
        _mediaPlayer.Volume = (int)Math.Clamp(_volume.Value, 0, 100);
    }

    private void DeletePreview()
    {
        if (_previewPath is null)
        {
            return;
        }
        TryDeleteFile(_previewPath);
        _previewPath = null;
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task ExportAsync(string kind)
    {
        if (_video is null || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var (title, extension, payload) = kind switch
        {
            "ivf" => ("Export IVF", "ivf", Nbs.ToIvf(_video)),
            "mp3" => ("Export Audio", "mp3", _video.Audio?.Mp3),
            _ => ("Export MKV", "mkv", Nbs.ToMkv(_video)),
        };
        if (payload is null)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = $"video.{extension}",
        });
        if (file is null)
        {
            return;
        }
        try
        {
            await File.WriteAllBytesAsync(file.Path.LocalPath, payload);
            _status.Text = $"Exported {Path.GetFileName(file.Path.LocalPath)}";
        }
        catch (Exception exception)
        {
            _status.Text = $"Export failed: {exception.Message}";
        }
    }

    private static string FormatTime(double seconds)
    {
        var total = (int)Math.Max(0, seconds);
        return $"{total / 60}:{total % 60:00}";
    }
}

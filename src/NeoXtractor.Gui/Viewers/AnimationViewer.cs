using System.Numerics;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using NeoXtractor.Core.Animation;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Audio.Wwise;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Gui.Viewers;

public sealed class AnimationViewer : ViewerBase
{
    private readonly TextBlock _description = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _time = new();
    private readonly TextBlock _active = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _audioStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _audioAliases = new() { MinWidth = 90, MaxWidth = 240 };
    private readonly AutoCompleteBox _eventName = new() { PlaceholderText = "Wwise event name", MinimumPrefixLength = 2,
        FilterMode = AutoCompleteFilterMode.Contains, Width = 270 };
    private readonly Button _bindAudio = new() { Content = "Bind event" };
    private readonly WrapPanel _audioControls = new() { IsVisible = false, Orientation = Orientation.Horizontal };
    private readonly Dictionary<AnimationAudioKey, string> _audioBindings = [];
    private AnimationAudioBindings? _automaticAudio;
    private bool _timelinePending = true;
    private string? _audioModel;
    private CancellationTokenSource? _bindingRequest;
    private readonly Button _play = new() { Content = "Play timeline", IsEnabled = false };
    private readonly Button _stop = new() { Content = "Stop", IsEnabled = false };
    private readonly CheckBox _loop = new() { Content = "Loop" };
    private readonly CheckBox _mute = new() { Content = "Mute" };
    private readonly CheckBox _follow = new() { Content = "Follow motion", IsChecked = true, IsEnabled = false };
    private readonly Button _front = new() { Content = "Front", IsEnabled = false };
    private readonly Button _side = new() { Content = "Side", IsEnabled = false };
    private readonly Button _resetView = new() { Content = "Reset view", IsEnabled = false };
    private Vector3? _lastRoot;
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsEnabled = false };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 80, Width = 84 };
    private readonly ListBox _events = new() { MaxHeight = 130 };
    private readonly ComboBox _models = new() { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly MeshRenderControl _render = new(allowGpu: false) { DrawBones = false, DrawText = false, IsVisible = false };
    private NativeMotion? _motion;
    private MeshMotionPlayer? _motionPlayer;
    private CancellationTokenSource? _modelRequest;
    private IGimPreviewProvider? ModelProvider => GameId is null ? null : GamePlugins.Get(GameId)?.GetCapability<IGimPreviewProvider>();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = new();
    private AnimationDescription? _clip;
    private MediaPlayer? _player;
    private Media? _media;
    private string? _temporaryAudio;
    private string _descriptorPath = "";
    private double _position;
    private double _soundStart;
    private int _nextCue;
    private AnimationCue? _seekCue;
    private bool _updating;
    private long _generation;
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _audioRequest;

    public override string ViewerName => "Animation Viewer";
    public override IReadOnlySet<string> AcceptedExtensions { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "animation", "cpdanimation" };

    public AnimationViewer()
    {
        _play.Click += (_, _) => Toggle();
        _stop.Click += (_, _) => Stop();
        _front.Click += (_, _) => _render.FrameCurrentPose(0f);
        _side.Click += (_, _) => _render.FrameCurrentPose(-MathF.PI / 2f);
        _resetView.Click += (_, _) => _render.FrameCurrentPose();
        _mute.IsCheckedChanged += (_, _) => ApplyVolume();
        _volume.ValueChanged += (_, _) => ApplyVolume();
        _seek.ValueChanged += (_, _) =>
        {
            if (_updating || _clip is null) return;
            Seek(_seek.Value);
        };
        _events.SelectionChanged += (_, _) =>
        {
            if (_updating || _clip is null || _events.SelectedIndex < 0) return;
            Seek(_clip.Cues[_events.SelectedIndex].Time);
        };
        _models.SelectionChanged += async (_, _) => { if (_models.SelectedItem is string path) await LoadModelAsync(path); };
        _audioAliases.SelectionChanged += (_, _) => ShowAudioBinding();
        _bindAudio.Click += async (_, _) => await BindAudioAsync();
        _timer.Tick += (_, _) => Tick();
        var controls = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in new Control[] { _play, _stop, _loop, _mute, _volume, _follow, _front, _side, _resetView })
        {
            control.Margin = new Thickness(0, 0, 6, 4);
            controls.Children.Add(control);
        }
        foreach (var control in new Control[] { _audioAliases, _eventName, _bindAudio })
        {
            control.Margin = new Thickness(0, 0, 6, 4);
            _audioControls.Children.Add(control);
        }
        var top = new StackPanel { Spacing = 6, Margin = new Thickness(8), Children =
            { _description, _models, controls, _seek, _time, _status, _audioStatus, _audioControls, _active } };
        var layout = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        DockPanel.SetDock(_events, Dock.Bottom);
        layout.Children.Add(_events);
        layout.Children.Add(_render);
        Content = layout;
    }

    public override void SetFile(ArchiveEntry entry) => _ = SetFileAsync(entry);

    public override async Task SetFileAsync(ArchiveEntry entry)
    {
        UnloadFile();
        var extension = entry.SourceExtension.TrimStart('.').ToLowerInvariant();
        if (!AcceptedExtensions.Contains(extension)) extension = entry.Extension.TrimStart('.').ToLowerInvariant();
        _descriptorPath = entry.Filename.Replace('\\', '/');
        var generation = _generation;
        using var request = new CancellationTokenSource();
        _request = request;
        _description.Text = "Resolving native animation resources...";
        try
        {
            var archive = Archive;
            var path = _descriptorPath;
            var payload = entry.Data;
            var provider = ModelProvider;
            var preview = await Task.Run(() =>
            {
                var result = AnimationResourceReader.Load(archive, path, payload, extension, request.Token);
                var decoded = result.MotionResources.Where(resource => resource.Motion is not null).ToArray();
                var native = decoded.Length == 1 ? decoded[0].Motion : null;
                IReadOnlyList<string> models = [];
                if (archive is not null && provider is not null && native is { SkeletonPath.Length: > 0, Tracks.Count: > 0 })
                {
                    try { models = provider.FindModelsForSkeleton(archive, native.SkeletonPath, request.Token); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
                    {
                        NeoXtractor.Core.Infrastructure.Log.Warning($"Animation model discovery failed: {ex.Message}");
                    }
                }
                var audio = AnimationAudioBindings.Prepare(archive, path, models.FirstOrDefault(), result.Description, request.Token);
                return (result, native, models, audio);
            }, request.Token);
            if (generation != _generation || request.IsCancellationRequested) return;
            _motion = preview.native;
            _clip = preview.result.Description;
            if (_clip is null && _motion is { } native)
                _clip = new AnimationDescription(native.Name, [], [], 0, native.Duration, 1, native.Loop, []);
            var motion = string.Join("\n", preview.result.MotionResources.Select(resource =>
                $"{resource.Path} | " + (resource.ByteLength is { } length
                    ? $"{length:N0} bytes, {(resource.Motion is { } m ? DescribeMotion(m) : resource.Error ?? (resource.Recognized ? "RAWANIMA" : "unrecognized"))}" : "not found")));
            _description.Text = (_clip is { } clip
                ? $"{clip.Name} | {clip.Duration:F2} s | {clip.Cues.Count} cues"
                : "No animation descriptor found.") + (motion.Length > 0 ? "\n" + motion : "");
            _models.ItemsSource = preview.models;
            _models.IsVisible = preview.models.Count > 0;
            _render.IsVisible = _motion is { Tracks.Count: > 0 };
            _status.Text = _motion is null ? "Motion unavailable or unsupported. Timeline preview only."
                : _motion.Tracks.Count == 0 ? "No joint tracks. Timeline preview only."
                : preview.models.Count == 0 ? "Motion decoded; no matching GIM model found."
                : "Select a model for the animation.";
            ApplyAudioBindings(preview.audio, preview.models.FirstOrDefault());
            if (_clip is { } loaded)
            {
                _seek.Maximum = Math.Max(0.001, loaded.Duration);
                _loop.IsChecked = loaded.Loop;
                _events.ItemsSource = loaded.Cues.Select(cue =>
                    $"{cue.Time.ToString("F3", CultureInfo.InvariantCulture)} s    {cue.ActionType ?? cue.Track}    {cue.Event}" +
                    (string.IsNullOrEmpty(cue.Resource) ? "" : $"    {cue.Resource}")).ToArray();
                _play.IsEnabled = loaded.Duration > 0;
                _stop.IsEnabled = _seek.IsEnabled = true;
                Draw();
            }
            if (preview.models.Count > 0) _models.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or ArgumentException or
                                  InvalidOperationException or NotSupportedException)
        {
            if (generation == _generation) _status.Text = $"Cannot load animation: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
        }
    }

    private static string DescribeMotion(NativeMotion motion)
    {
        var text = $"{motion.Tracks.Count} joints, {motion.FramesPerSecond:g} FPS";
        if (motion.UnnamedTracks != 0) text += $" | Skipped {motion.UnnamedTracks} unnamed tracks";
        if (motion.SkippedKeys != 0) text += $" | Skipped {motion.SkippedKeys} invalid keys";
        return text;
    }

    private void ApplyAudioBindings(AnimationAudioBindings bindings, string? model)
    {
        _audioModel = model;
        _automaticAudio = bindings;
        _audioStatus.Text = bindings.Status;
        _audioAliases.ItemsSource = bindings.References;
        _eventName.ItemsSource = bindings.EventNames;
        _audioControls.IsVisible = Archive is IArchiveAudioEventSource && bindings.References.Length > 0;
        if (_audioControls.IsVisible) _audioAliases.SelectedIndex = 0;
        ShowAudioBinding();
    }

    private string? BoundEvent(AnimationAudioKey key) =>
        _audioBindings.GetValueOrDefault(key) ?? _automaticAudio?.Events.GetValueOrDefault(key);

    private void ShowAudioBinding()
    {
        _eventName.Text = _audioAliases.SelectedItem is AnimationAudioKey key ? BoundEvent(key) ?? "" : "";
        ToolTip.SetTip(_eventName, _eventName.Text);
    }

    private async Task BindAudioAsync()
    {
        if (Archive is not IArchiveAudioEventSource audio || _audioAliases.SelectedItem is not AnimationAudioKey alias ||
            string.IsNullOrWhiteSpace(_eventName.Text)) return;
        var name = _eventName.Text.Trim();
        var generation = _generation;
        _bindingRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _bindingRequest = request;
        _bindAudio.IsEnabled = false;
        _audioStatus.Text = $"Checking Wwise event: {name}...";
        try
        {
            var selection = _automaticAudio?.Selection;
            var found = await Task.Run(() => audio.CanPreviewAudioEvent(name, request.Token, selection), request.Token);
            if (generation != _generation || request.IsCancellationRequested) return;
            if (!found) { _audioStatus.Text = $"No playable media found for {name}."; return; }
            _audioBindings[alias] = name;
            ShowAudioBinding();
            _audioStatus.Text = $"Bound {alias} to {name} for this animation.";
            Seek(CurrentTime());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (generation == _generation && !request.IsCancellationRequested) _audioStatus.Text = $"Cannot bind event: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_bindingRequest, request))
            {
                _bindingRequest = null;
                _bindAudio.IsEnabled = true;
            }
        }
    }

    private async Task LoadModelAsync(string path)
    {
        if (Archive is not { } archive || ModelProvider is not { } provider || _motion is not { } motion) return;
        _modelRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _modelRequest = request;
        _motionPlayer = null;
        _lastRoot = null;
        _follow.IsEnabled = _front.IsEnabled = _side.IsEnabled = _resetView.IsEnabled = false;
        _render.UnloadMesh();
        _status.Text = "Loading skinned model...";
        var generation = _generation;
        var descriptorPath = _descriptorPath;
        var clip = _clip;
        var rebind = _audioModel != path && _automaticAudio is { References.Length: > 0 };
        try
        {
            if (rebind)
            {
                var bindings = await Task.Run(() => AnimationAudioBindings.Prepare(archive, descriptorPath, path, clip, request.Token), request.Token);
                if (generation != _generation || request.IsCancellationRequested || !ReferenceEquals(_modelRequest, request)) return;
                ApplyAudioBindings(bindings, path);
                if (_clock.IsRunning || _position > 0) Seek(CurrentTime());
            }
            var result = await Task.Run(() =>
            {
                var descriptor = AnimationResourceReader.Read(archive, path, request.Token)
                    ?? throw new FileNotFoundException("Matching GIM is unavailable.");
                var scene = provider.Load(archive, path, descriptor, null, TextureViewer.ConvertEntry, request.Token);
                var player = new MeshMotionPlayer(scene.Mesh, motion);
                return (scene, player);
            }, request.Token);
            if (generation != _generation || request.IsCancellationRequested || !ReferenceEquals(_modelRequest, request)) return;
            _render.LoadMesh(result.scene.Mesh, result.scene.FaceTextures, result.scene.AlphaCutoff);
            _motionPlayer = result.player;
            _follow.IsEnabled = _front.IsEnabled = _side.IsEnabled = _resetView.IsEnabled = true;
            if (!_clock.IsRunning) _play.Content = PlayLabel;
            var kind = result.player.IsStaticPose ? "Static pose" : "Skeletal motion";
            _status.Text = $"{kind} | {result.player.MatchedJoints}/{result.player.JointCount} matched joints | Albedo preview";
            if (result.scene.Diagnostics.Count > 0) _status.Text += "\n" + string.Join(", ", result.scene.Diagnostics.Distinct());
            Draw(CurrentTime());
            _render.FrameCurrentPose(0f);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            if (generation == _generation && !request.IsCancellationRequested) _status.Text = $"Cannot animate model: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_modelRequest, request)) _modelRequest = null;
        }
    }

    private string PlayLabel => _motionPlayer is { IsStaticPose: false } ? "Play animation" : "Play timeline";

    private void Toggle()
    {
        if (_clip is null || _clip.Duration <= 0) return;
        if (_clock.IsRunning)
        {
            _position = CurrentTime();
            _clock.Reset();
            _timer.Stop();
            if (_player is { IsPlaying: true }) _player.SetPause(true);
            _play.Content = PlayLabel;
            Draw();
            return;
        }
        if (_position >= _clip.Duration) { _position = 0; _nextCue = 0; _seekCue = null; _timelinePending = true; }
        _clock.Restart();
        _timer.Start();
        _play.Content = "Pause";
        if (_player is not null)
        {
            _player.Play();
            _player.SetRate((float)_clip.DefaultRate);
        }
        Tick();
    }

    private double CurrentTime() => _clip is null ? 0 :
        Math.Clamp(_position + _clock.Elapsed.TotalSeconds * _clip.DefaultRate, 0, _clip.Duration);

    private void Tick()
    {
        if (_clip is null || !_clock.IsRunning) return;
        var time = CurrentTime();
        var timeline = _audioBindings.Count == 0 ? _automaticAudio?.Timeline : null;
        if (timeline is not null && _timelinePending)
        {
            _timelinePending = false;
            _seekCue = null;
            _ = PlayAudioAsync("animation mix", 0, timeline);
        }
        else if (timeline is null && _seekCue is { } previous)
        {
            _seekCue = null;
            _ = PlayCueAsync(previous);
        }
        while (_nextCue < _clip.Cues.Count && _clip.Cues[_nextCue].Time <= time)
        {
            var cue = _clip.Cues[_nextCue++];
            _active.Text = $"Cue: {cue.ActionType ?? cue.Track} {cue.Event}";
            if (cue.IsAudio && timeline is null)
            {
                if (AnimationResourceReader.IsDirectAudio(cue.Resource) || Archive is IArchiveAudioEventSource) _ = PlayCueAsync(cue);
                else _audioStatus.Text = "No Wwise audio event provider.";
            }
        }
        if (_player is { IsPlaying: true } player)
        {
            var milliseconds = Math.Max(0, (time - _soundStart) * 1000);
            if (player.Length > 0 && milliseconds >= player.Length)
                ReleaseAudio();
            // VLC's playback clock can stay at zero for most of a short effect.
            else if (player.IsSeekable && player.Length > 1500 && player.Time > 0 &&
                     Math.Abs(player.Time - milliseconds) > 500)
                player.Time = (long)milliseconds;
        }
        if (time >= _clip.Duration)
        {
            ReleaseAudio();
            if (_loop.IsChecked == true)
            {
                _position = 0;
                _nextCue = 0;
                _seekCue = null;
                _timelinePending = true;
                _clock.Restart();
                Draw(0);
            }
            else
            {
                _position = time;
                _clock.Reset();
                _timer.Stop();
                _play.Content = PlayLabel;
                Draw();
            }
            return;
        }
        Draw(time);
    }

    private Task PlayCueAsync(AnimationCue cue) => PlayAudioAsync(BoundEvent(cue.AudioKey) ?? cue.Resource, cue.Time);

    private async Task PlayAudioAsync(string? reference, double startTime, byte[]? timeline = null)
    {
        if (Archive is not { } archive || string.IsNullOrWhiteSpace(reference))
        {
            _audioStatus.Text = "Audio cue has no resource reference.";
            return;
        }
        ReleaseAudio();
        var generation = _generation;
        var path = _descriptorPath;
        using var request = new CancellationTokenSource();
        _audioRequest = request;
        var selection = _automaticAudio?.Selection;
        string? temporary = null;
        try
        {
            temporary = await Task.Run(() =>
            {
                var entry = timeline is not null ? new ArchiveEntry { Filename = "timeline.wav", Extension = "wav", Data = timeline }
                    : AnimationResourceReader.IsDirectAudio(reference)
                    ? AnimationResourceReader.ReadDirectAudio(archive, path, reference, request.Token)
                    : (archive as IArchiveAudioEventSource)?.ResolveAudioEvent(reference, request.Token, selection);
                if (entry is null) return null;
                var extension = entry.Extension.ToLowerInvariant();
                var clip = new AudioClip(entry.Data, extension);
                var target = extension == "wem" ? AudioClip.PlayableWemFormat(Wem.Probe(entry.Data).Codec) : extension;
                var bytes = clip.ConvertTo(target).Data;
                request.Token.ThrowIfCancellationRequested();
                var file = Path.Combine(Path.GetTempPath(), $"neox_anim_{Guid.NewGuid():N}.{target}");
                try { File.WriteAllBytes(file, bytes); return file; }
                catch { Delete(file); throw; }
            }, request.Token);
            if (generation != _generation || request.IsCancellationRequested) return;
            if (temporary is null)
            {
                _audioStatus.Text = $"Audio resource not found: {reference}. Select a Wwise event for the alias if needed.";
                return;
            }
            var vlc = LibVlcProvider.Instance ?? throw new NotSupportedException("LibVLC is unavailable.");
            _temporaryAudio = temporary;
            temporary = null;
            _player = new MediaPlayer(vlc);
            _media = new Media(vlc, _temporaryAudio, FromType.FromPath);
            _media.AddOption(":file-caching=40");
            var offset = _position - startTime;
            if (offset > 0.01) _media.AddOption(":start-time=" + offset.ToString("F3", CultureInfo.InvariantCulture));
            var player = _player;
            player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (generation != _generation || !ReferenceEquals(_player, player)) return;
                ReleaseAudio();
                _audioStatus.Text = $"Playback failed: {reference}.";
            });
            _player.Media = _media;
            _soundStart = startTime;
            ApplyVolume();
            if (_clock.IsRunning && !_player.Play()) throw new InvalidOperationException("Audio playback could not start.");
            _player.SetRate((float)(_clip?.DefaultRate ?? 1));
            _audioStatus.Text = timeline is null ? $"Audio: {reference}" : _automaticAudio?.Status;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation == _generation && !request.IsCancellationRequested)
            {
                ReleaseAudio();
                _audioStatus.Text = $"Audio unavailable ({reference}): {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_audioRequest, request)) _audioRequest = null;
            Delete(temporary);
        }
    }

    private void Seek(double time)
    {
        ReleaseAudio();
        _timelinePending = true;
        _position = time;
        if (_clock.IsRunning) _clock.Restart();
        _nextCue = 0;
        if (_clip is { } clip)
        {
            while (_nextCue < clip.Cues.Count && clip.Cues[_nextCue].Time < time) _nextCue++;
            _seekCue = clip.Cues.Take(_nextCue).LastOrDefault(cue =>
                cue.IsAudio &&
                (AnimationResourceReader.IsDirectAudio(cue.Resource) || Archive is IArchiveAudioEventSource));
        }
        _active.Text = "";
        Draw();
    }

    private void ApplyVolume()
    {
        if (_player is not null) _player.Volume = _mute.IsChecked == true ? 0 : (int)_volume.Value;
    }

    private void Draw(double? time = null)
    {
        var value = Math.Clamp(time ?? _position, 0, _clip?.Duration ?? 0);
        _updating = true;
        _seek.Value = value;
        _events.SelectedIndex = _nextCue - 1;
        _updating = false;
        _time.Text = $"{value:F2} / {_clip?.Duration ?? 0:F2} s";
        if (_motionPlayer is { } player)
        {
            try
            {
                player.Sample(value + (_clip?.StartTime ?? 0));
                _render.SetDeformedGeometry(player.Positions, player.Normals);
                if (_follow.IsChecked == true && _lastRoot is { } last && player.RootPosition is { } current)
                    _render.FollowRootDelta(current - last);
                _lastRoot = player.RootPosition;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
            {
                _motionPlayer = null;
                _lastRoot = null;
                _follow.IsEnabled = _front.IsEnabled = _side.IsEnabled = _resetView.IsEnabled = false;
                _status.Text = $"Cannot evaluate pose: {ex.Message}";
            }
        }
    }

    private void Stop()
    {
        _timelinePending = true;
        _clock.Reset();
        _timer.Stop();
        _position = 0;
        _nextCue = 0;
        _seekCue = null;
        ReleaseAudio();
        _play.Content = PlayLabel;
        _active.Text = "";
        Draw();
    }

    private void ReleaseAudio()
    {
        _audioRequest?.Cancel();
        _audioRequest = null;
        if (_player is not null)
        {
            _player.Stop();
            _player.Media = null;
            _player.Dispose();
            _player = null;
        }
        _media?.Dispose();
        _media = null;
        Delete(_temporaryAudio);
        _temporaryAudio = null;
    }

    private static void Delete(string? file)
    {
        if (file is null) return;
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public override void UnloadFile()
    {
        ++_generation;
        _request?.Cancel();
        _modelRequest?.Cancel();
        _bindingRequest?.Cancel();
        _bindingRequest = null;
        _audioBindings.Clear();
        _automaticAudio = null;
        _audioModel = null;
        _audioAliases.ItemsSource = null;
        _eventName.ItemsSource = null;
        _eventName.Text = "";
        _bindAudio.IsEnabled = true;
        _audioControls.IsVisible = false;
        _motion = null;
        _motionPlayer = null;
        _lastRoot = null;
        _follow.IsEnabled = _front.IsEnabled = _side.IsEnabled = _resetView.IsEnabled = false;
        _models.ItemsSource = null;
        _models.IsVisible = _render.IsVisible = false;
        _render.UnloadMesh();
        Stop();
        _clip = null;
        _events.ItemsSource = null;
        _play.IsEnabled = _stop.IsEnabled = _seek.IsEnabled = false;
        _description.Text = _status.Text = _time.Text = _audioStatus.Text = "";
    }
}

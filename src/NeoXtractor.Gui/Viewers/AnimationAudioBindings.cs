using NeoXtractor.Core.Animation;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Gui.Viewers;

internal sealed record AnimationAudioBindings(AnimationAudioKey[] References,
    IReadOnlyDictionary<AnimationAudioKey, string> Events, IReadOnlyList<string> EventNames, string Status)
{
    internal byte[]? Timeline { get; init; }
    internal AudioEventSwitch? Selection { get; init; }

    internal static AnimationAudioBindings Prepare(IArchiveReader? archive, string path, string? modelPath,
        AnimationDescription? description, CancellationToken token)
    {
        var cues = description?.Cues.Where(cue => cue.IsAudio).ToArray() ?? [];
        var keys = cues.Where(cue => !AnimationResourceReader.IsDirectAudio(cue.Resource) &&
                (!string.IsNullOrWhiteSpace(cue.Resource) || !string.IsNullOrEmpty(cue.ObjectId)))
            .Select(cue => cue.AudioKey).Distinct().ToArray();
        var events = new Dictionary<AnimationAudioKey, string>();
        if (keys.Length == 0)
            return new(keys, events, [], cues.Length == 0 ? "No audio cues in this animation." : $"Audio: {cues.Length} cues.");
        if (archive is not IArchiveAudioEventSource audio)
            return new(keys, events, [], "No Wwise event provider for this archive.");

        try
        {
            var bindings = audio.GetAnimationAudioBindings(path, modelPath, keys, token);
            var selection = audio.GetAnimationSwitch(path, modelPath, token);
            audio.PrepareAudioEvents(token);
            var names = audio.GetAudioEventNames(token);
            var resolved = 0;
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                var name = bindings.GetValueOrDefault(key) ?? key.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (bindings.ContainsKey(key)) events[key] = name;
                try
                {
                    if (audio.CanPreviewAudioEvent(name, token, selection)) resolved++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    Log.Warning($"Wwise reference {name}: {ex.Message}");
                }
            }
            var status = $"Wwise mounted | {resolved}/{keys.Length} event references resolved | {cues.Length} audio cues";
            if (resolved != keys.Length) status += " | Some events have no playable media.";
            // Initialize the shared player on the preparation worker, before the first short cue.
            if (resolved > 0 && LibVlcProvider.Instance is null) status += " | LibVLC unavailable.";
            var timeline = resolved == keys.Length && description is not null
                ? AnimationAudioTimeline.TryMix(audio, cues, events, description.Duration, token, selection) : null;
            return new(keys, events, names, status) { Timeline = timeline, Selection = selection };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Log.Warning($"Wwise preview preparation failed: {ex.Message}");
            return new(keys, events, [], $"Wwise mount failed: {ex.Message}");
        }
    }
}

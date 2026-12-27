using System.Buffers.Binary;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Audio.Wwise;
using NeoXtractor.Core.Infrastructure;
using NVorbis;

namespace NeoXtractor.Core.Animation;

public static class AnimationAudioTimeline
{
    // Opening a player per footstep can take longer than the interval between cues.
    public static byte[]? TryMix(IArchiveAudioEventSource audio, IReadOnlyList<AnimationCue> cues,
        IReadOnlyDictionary<AnimationAudioKey, string> bindings, double duration, CancellationToken token,
        AudioEventSwitch? selection = null)
    {
        if (cues.Count is < 2 or > 32 || !double.IsFinite(duration) || duration is <= 0 or > 20 ||
            cues.Any(cue => !cue.IsAudio || cue.Time < 0 || cue.Time >= duration || !double.IsFinite(cue.Time) ||
                AnimationResourceReader.IsDirectAudio(cue.Resource))) return null;

        try
        {
            float[]? mix = null;
            var sampleRate = 0;
            var channels = 0;
            var buffer = new float[4096];
            for (var index = 0; index < cues.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var cue = cues[index];
                var name = bindings.GetValueOrDefault(cue.AudioKey) ?? cue.Resource;
                if (string.IsNullOrEmpty(name) || audio.ResolveAudioEvent(name, token, selection) is not { Extension: "wem" } entry ||
                    entry.Data.Length > 1024 * 1024 || Wem.Probe(entry.Data).Codec != "vorbis") return null;

                using var stream = new MemoryStream(Wem.ToOgg(entry.Data), writable: false);
                using var reader = new VorbisReader(stream, false);
                if (mix is null)
                {
                    sampleRate = reader.SampleRate;
                    channels = reader.Channels;
                    if (sampleRate is < 8000 or > 48000 || channels is < 1 or > 2) return null;
                    mix = new float[(int)Math.Ceiling(duration * sampleRate) * channels];
                }
                if (reader.SampleRate != sampleRate || reader.Channels != channels) return null;
                var end = mix.Length;
                if (!cue.AllowAudioOverlap)
                {
                    for (var next = index + 1; next < cues.Count; next++)
                    {
                        if (cues[next].AudioKey != cue.AudioKey) continue;
                        end = (int)Math.Round(cues[next].Time * sampleRate) * channels;
                        break;
                    }
                }
                var start = (int)Math.Round(cue.Time * sampleRate) * channels;
                var pos = start;
                while (pos < end)
                {
                    token.ThrowIfCancellationRequested();
                    var count = reader.ReadSamples(buffer, 0, Math.Min(buffer.Length, end - pos));
                    if (count == 0) break;
                    for (var i = 0; i < count; i++) mix[pos++] += buffer[i];
                }
                if (pos == start) return null;
            }

            if (mix is null) return null;
            var wave = WemPcm.CreatePcmWav(mix.Length * 2, channels, sampleRate);
            for (var i = 0; i < mix.Length; i++)
            {
                var value = (short)Math.Clamp(MathF.Round(mix[i] * short.MaxValue), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(44 + 2 * i), value);
            }
            return wave;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
            InvalidOperationException or NotSupportedException or OverflowException or WemError)
        {
            Log.Debug($"Animation mix unavailable, using individual cues: {ex.Message}");
            return null;
        }
    }
}

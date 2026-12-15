using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.Audio.Fmod;
using NeoXtractor.Core.Audio.Wwise;

namespace NeoXtractor.Core.Audio;

public sealed record AudioBankTrack(string Name, string FileStem)
{
    public int StoredBytes { get; init; }
    public override string ToString() => Name;
}

public sealed record AudioClip(byte[] Data, string Extension)
{
    public static string PlayableWemFormat(string codec) => codec switch
    {
        "vorbis" => "ogg",
        "opus" => "opus",
        _ => "wav",
    };

    public AudioClip ConvertTo(string? target)
    {
        target = target?.TrimStart('.').ToLowerInvariant();
        if (target == "decoded")
        {
            target = Extension == "wem" ? PlayableWemFormat(Wem.Probe(Data).Codec) : Extension;
        }
        if (target is null || Extension == target)
        {
            return this;
        }

        if (Extension == "wem" && target is "ogg" or "opus" or "wav")
        {
            return new AudioClip(Wem.Convert(Data, target), target);
        }

        throw new NotSupportedException($"This track exports as .{Extension}. Conversion to .{target} is unavailable.");
    }
}

/// <summary>Lists and reads audio tracks from a sound bank.</summary>
public interface IAudioBank
{
    bool CanReadConcurrently => false;

    IReadOnlyList<AudioBankTrack> Tracks { get; }

    /// <summary>Reads one track using its zero-based position in the bank.</summary>
    AudioClip ReadTrack(int index);
}

public interface IWwiseMediaNames
{
    AudioBankTrack? ResolveMedia(uint id, string path);
}

public static class AudioBank
{
    public static string ResolveWemPath(string path, string? gameId)
    {
        if (string.IsNullOrEmpty(gameId) || !path.EndsWith(".wem", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var start = path.LastIndexOfAny(['/', '\\']) + 1;
        if (uint.TryParse(path.AsSpan(start, path.Length - start - 4), out var id) &&
            GamePlugins.Get(gameId)?.GetCapability<IWwiseMediaNames>() is { } names && names.ResolveMedia(id, path) is { } track)
        {
            return path[..start] + track.FileStem + ".wem";
        }
        return path;
    }

    public static bool IsBank(ReadOnlySpan<byte> data) =>
        data.StartsWith("BKHD"u8) || data.StartsWith("FSB5"u8);

    public static bool IsBankExtension(string extension) =>
        extension.Equals("bnk", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals("fsb", StringComparison.OrdinalIgnoreCase);

    public static IAudioBank Open(byte[] data) => Open(data, null, string.Empty);

    public static IAudioBank Open(byte[] data, string? gameId, string path)
    {
        if (data.AsSpan().StartsWith("FSB5"u8))
        {
            return new Fsb5Bank(data);
        }

        if (data.AsSpan().StartsWith("BKHD"u8))
        {
            var names = gameId is null ? null : GamePlugins.Get(gameId)?.GetCapability<IWwiseMediaNames>();
            return new WwiseBank(data, names, path);
        }

        throw new InvalidDataException("Unsupported audio bank. Expected Wwise BNK or FMOD FSB5.");
    }

    private sealed class WwiseBank : IAudioBank
    {
        public bool CanReadConcurrently => true;

        private readonly List<(uint ShortId, byte[] Wem)> _media;

        public WwiseBank(byte[] data, IWwiseMediaNames? names, string path)
        {
            _media = BnkContainer.ExtractWemMedia(data);
            Tracks = _media.Select(media =>
            {
                var id = media.ShortId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var track = names?.ResolveMedia(media.ShortId, path) ?? new AudioBankTrack(id, id);
                return track with { StoredBytes = media.Wem.Length };
            }).ToArray();
        }

        public IReadOnlyList<AudioBankTrack> Tracks { get; }

        public AudioClip ReadTrack(int index) => new(_media[index].Wem, "wem");
    }
}

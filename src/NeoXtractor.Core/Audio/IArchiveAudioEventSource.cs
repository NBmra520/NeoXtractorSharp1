using NeoXtractor.Core.Animation;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Audio;

public readonly record struct AudioEventSwitch(uint Group, uint Value);

public interface IArchiveAudioEventSource
{
    void PrepareAudioEvents(CancellationToken cancellationToken);
    ArchiveEntry? ResolveAudioEvent(string eventName, CancellationToken cancellationToken);
    ArchiveEntry? ResolveAudioEvent(string eventName, CancellationToken cancellationToken, AudioEventSwitch? selection) =>
        ResolveAudioEvent(eventName, cancellationToken);
    AudioEventSwitch? GetAnimationSwitch(string animationPath, string? modelPath, CancellationToken cancellationToken) => null;
    IReadOnlyList<string> GetAudioEventNames(CancellationToken cancellationToken) => [];
    IReadOnlyDictionary<AnimationAudioKey, string> GetAnimationAudioBindings(string animationPath,
        string? modelPath, IReadOnlyList<AnimationAudioKey> keys, CancellationToken cancellationToken) =>
        new Dictionary<AnimationAudioKey, string>();
    bool CanPreviewAudioEvent(string eventName, CancellationToken cancellationToken, AudioEventSwitch? selection = null) =>
        ResolveAudioEvent(eventName, cancellationToken, selection) is not null;
}

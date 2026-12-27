using NeoXtractor.Core.Archives;

namespace NeoXtractor.Core.Animation;

public sealed record AnimationResource(string Path, int? ByteLength, bool Recognized, NativeMotion? Motion = null, string? Error = null);
public sealed record AnimationPreview(AnimationDescription? Description, IReadOnlyList<AnimationResource> MotionResources);

public static class AnimationResourceReader
{
    public static AnimationPreview Load(IArchiveReader? archive, string path, byte[] payload, string extension,
        CancellationToken cancellationToken = default)
    {
        var resources = new List<AnimationResource>();
        AnimationDescription? description = null;
        if (extension == "cpdanimation")
        {
            resources.Add(Decode(path, payload, cancellationToken));
            var sibling = Path.ChangeExtension(path.Replace('\\', '/'), ".animation");
            if (archive is not null && Read(archive, sibling, cancellationToken) is { } metadata)
                description = AnimationDescription.Parse(metadata, Path.GetFileNameWithoutExtension(sibling));
        }
        else
            description = AnimationDescription.Parse(payload, Path.GetFileNameWithoutExtension(path));

        if (description is not null)
        {
            foreach (var reference in description.Dependencies.Where(p => p.EndsWith(".cpdanimation", StringComparison.OrdinalIgnoreCase)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (extension == "cpdanimation" && SameEntry(archive, reference, path))
                    continue;
                var data = archive is not null ? Read(archive, reference, cancellationToken) : null;
                resources.Add(Decode(reference, data, cancellationToken));
            }
        }
        return new(description, resources);
    }

    private static AnimationResource Decode(string path, byte[]? payload, CancellationToken token)
    {
        if (payload is null) return new(path, null, false);
        if (!payload.AsSpan().StartsWith("RAWANIMA"u8)) return new(path, payload.Length, false);
        try
        {
            var motion = RawAnimationReader.Parse(payload, token);
            return new(path, payload.Length, true, motion with { SkeletonPath = ResolveSkeletonPath(path, motion.SkeletonPath) });
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return new(path, payload.Length, true, Error: ex.Message);
        }
    }

    private static string ResolveSkeletonPath(string owner, string reference)
    {
        var relative = reference.Replace('\\', '/');
        if (relative.Length == 0 || relative.Contains(':') || relative.Contains('\0')) return "";
        var path = owner.Replace('\\', '/');
        var root = path.Split('/')[0];
        var combined = relative.StartsWith('/') || relative.StartsWith(root + "/", StringComparison.Ordinal)
            ? relative.TrimStart('/') : path[..(path.LastIndexOf('/') + 1)] + relative;
        var stack = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count == 0) return "";
                stack.RemoveAt(stack.Count - 1);
            }
            else stack.Add(part);
        }
        return string.Join('/', stack);
    }

    private static bool SameEntry(IArchiveReader? archive, string reference, string path)
    {
        if (string.Equals(reference.Replace('\\', '/'), path.Replace('\\', '/'), StringComparison.Ordinal)) return true;
        if (archive is null) return false;
        var index = archive.FindEntryByPathHash(reference);
        return index >= 0 && index == archive.FindEntryByPathHash(path);
    }

    public static bool IsDirectAudio(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.GetExtension(path).ToLowerInvariant() is ".wem" or ".wav" or ".ogg" or ".opus";

    public static ArchiveEntry? ReadDirectAudio(IArchiveReader archive, string descriptorPath, string reference,
        CancellationToken cancellationToken)
    {
        if (!IsDirectAudio(reference)) return null;
        var data = Read(archive, reference, cancellationToken);
        if (data is null && !reference.Contains('/') && !reference.Contains('\\'))
        {
            var directory = descriptorPath.Replace('\\', '/');
            var slash = directory.LastIndexOf('/');
            if (slash >= 0) data = Read(archive, directory[..(slash + 1)] + reference, cancellationToken);
        }
        return data is null ? null : new ArchiveEntry { Filename = reference,
            Extension = Path.GetExtension(reference).TrimStart('.').ToLowerInvariant(), Data = data };
    }

    public static byte[]? Read(IArchiveReader archive, string path, CancellationToken token)
    {
        if (!archive.CanReloadEntries) return null;
        var normalized = path.Replace('\\', '/');
        if (normalized.Length == 0 || normalized.StartsWith('/') || normalized.Contains(':') ||
            normalized.Contains('\0') || normalized.Split('/').Any(part => part is ".." or "." or ""))
            return null;
        if (archive.ReadResource(normalized, token) is { } data) return data;
        // Some archive readers expose logical filenames but do not implement hashed lookup.
        foreach (var entry in archive.EnumerateEntries())
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(entry.Info.Filename.Replace('\\', '/'), normalized, StringComparison.Ordinal)) continue;
            var decoded = entry.Decode();
            if (decoded.GetLoadError() is null && decoded.Data.Length > 0) return decoded.Data;
        }
        return null;
    }
}

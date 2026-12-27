using System.Globalization;
using System.Text.RegularExpressions;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Wpk;

/// <summary>
/// Path and file-handle helpers for IDX/WPK archives (core/wpk/paths.py).
/// </summary>
public sealed class WpkPathResolver
{
    private readonly IdxWpkFile _reader;
    private readonly IDependencyMountSession<uint, FileStream> _payloads =
        new DependencyMountSession<uint, FileStream>(cacheMisses: true);
    private readonly Dictionary<string, string> _slotDirCache = [];
    private readonly HashSet<uint> _failedOpens = [];
    private readonly HashSet<string> _openedPayloadPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public WpkPathResolver(IdxWpkFile reader) => _reader = reader;

    public IReadOnlyList<string> OpenedPayloadPaths
    {
        get { lock (_gate) return _openedPayloadPaths.ToArray(); }
    }

    /// <summary>NeoX names payload packs in hex: package 0x10 is &lt;stem&gt;10.wpk.</summary>
    public static string PkgName(uint pkgId) => pkgId.ToString("x", CultureInfo.InvariantCulture);

    /// <summary>Return the package id encoded in a WPK file name, or null.</summary>
    public static uint? ParseWpkSuffix(string fileName, string stem)
    {
        var lower = fileName.ToLowerInvariant();
        if (!lower.EndsWith(".wpk", StringComparison.Ordinal) || !lower.StartsWith(stem.ToLowerInvariant(), StringComparison.Ordinal))
        {
            return null;
        }
        var suffix = lower[stem.Length..^4].TrimStart('_').TrimStart('0');
        if (suffix.Length == 0)
        {
            return 0;
        }
        return uint.TryParse(suffix, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    public IEnumerable<string> IterWpkPathCandidates(uint pkgId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static IEnumerable<string> Push(HashSet<string> seen, string? candidate)
        {
            if (string.IsNullOrEmpty(candidate))
            {
                yield break;
            }
            var normalized = Path.GetFullPath(candidate);
            if (seen.Add(normalized))
            {
                yield return normalized;
            }
        }

        if (_reader.CustomWpkPaths.TryGetValue(pkgId, out var custom))
        {
            foreach (var path in Push(seen, custom))
            {
                yield return path;
            }
        }

        var name = PkgName(pkgId);
        foreach (var path in Push(seen, Path.Combine(_reader.BaseDir, $"{_reader.BaseStem}{name}.wpk")))
        {
            yield return path;
        }
        foreach (var path in Push(seen, Path.Combine(_reader.BaseDir, $"{_reader.BaseStem}_{name}.wpk")))
        {
            yield return path;
        }

        if (!Directory.Exists(_reader.BaseDir))
        {
            yield break;
        }

        var regex = new Regex(
            $"^{Regex.Escape(_reader.BaseStem)}_?0*{Regex.Escape(name)}\\.wpk$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var fileName in Directory.EnumerateFiles(_reader.BaseDir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (fileName is not null && regex.IsMatch(fileName))
            {
                foreach (var path in Push(seen, Path.Combine(_reader.BaseDir, fileName)))
                {
                    yield return path;
                }
            }
        }
    }

    public string FindWpkPath(uint pkgId)
    {
        if (_reader.Mode == "wpk")
        {
            return _reader.WpkPath ?? _reader.FilePath;
        }

        lock (_gate)
        {
            foreach (var candidate in IterWpkPathCandidates(pkgId))
            {
                if (File.Exists(candidate))
                {
                    _reader.CustomWpkPaths[pkgId] = candidate;
                    return candidate;
                }
            }

            if (_reader.CustomWpkPaths.TryGetValue(pkgId, out var custom))
            {
                return custom;
            }
        }
        return Path.Combine(_reader.BaseDir, $"{_reader.BaseStem}{PkgName(pkgId)}.wpk");
    }

    public static bool IsSlotFilePkg(uint pkgId) => pkgId > 15;

    public string GetSlotFileDir(string? baseDir = null)
    {
        var root = Path.GetFullPath(baseDir ?? _reader.BaseDir);
        lock (_gate)
        {
            if (_slotDirCache.TryGetValue(root, out var cached))
            {
                return cached;
            }
        }

        var stem = _reader.BaseStem;
        var stripped = Regex.Replace(stem, @"\d+$", "");
        var candidates = new List<string> { stem };
        if (stripped.Length > 0 && stripped != stem)
        {
            candidates.Add(stripped);
        }

        var resolved = Path.Combine(root, stripped.Length > 0 ? stripped : stem);
        foreach (var name in candidates)
        {
            var candidate = Path.Combine(root, name);
            if (Directory.Exists(candidate))
            {
                resolved = candidate;
                break;
            }
        }
        lock (_gate)
        {
            if (_slotDirCache.TryGetValue(root, out var cached))
            {
                return cached;
            }
            _slotDirCache[root] = resolved;
        }
        return resolved;
    }

    public FileStream? GetWpkHandle(uint pkgId)
    {
        lock (_gate)
        {
            return _payloads.GetOrMount(pkgId, OpenPayload);
        }
    }

    private FileStream? OpenPayload(uint pkgId)
    {
        var wpkPath = FindWpkPath(pkgId);
        if (!File.Exists(wpkPath))
        {
            Log.Warning($"WPK not found for package 0x{pkgId:X}: {wpkPath}");
            return null;
        }

        try
        {
            // Retry the open on later rows, but wait out sharing violations only once.
            var handle = SharedFile.OpenRead(wpkPath, retrySharingViolations: !_failedOpens.Contains(pkgId));
            _failedOpens.Remove(pkgId);
            _openedPayloadPaths.Add(wpkPath);
            return handle;
        }
        catch (IOException)
        {
            _failedOpens.Add(pkgId);
            throw;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _failedOpens.Clear();
            _payloads.Clear();
            _openedPayloadPaths.Clear();
        }
    }
}

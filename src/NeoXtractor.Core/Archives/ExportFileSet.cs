namespace NeoXtractor.Core.Archives;

/// <summary>Commits completed files for one batch. Source order decides who keeps a shared name.</summary>
internal sealed class ExportFileSet(string? sourceFolder)
{
    private readonly record struct Output((int Item, int Track) Order, string? OriginalPath = null);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Output> _files =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public int Written => _files.Count;
    public int Renamed { get; private set; }

    public void Commit(string temp, string path, int item, int track, CancellationToken token)
    {
        var current = new Output((item, track));
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(path, out var previous))
            {
                ProtectSource(path);
                File.Move(temp, path, overwrite: true);
                _files.Add(path, current);
                return;
            }

            // A requested name takes precedence over a generated suffix, even if it arrives later.
            if (previous.OriginalPath is null && previous.Order.CompareTo(current.Order) > 0)
            {
                var alternate = AlternatePath(path, current);
                File.Move(temp, alternate);
                _files.Add(alternate, current with { OriginalPath = path });
                Renamed++;
                return;
            }

            var original = previous.OriginalPath ?? path;
            var backup = AlternatePath(original, previous);
            File.Move(path, backup);
            try
            {
                File.Move(temp, path);
            }
            catch
            {
                File.Move(backup, path);
                throw;
            }

            _files.Add(backup, previous with { OriginalPath = original });
            _files[path] = current;
            if (previous.OriginalPath is null)
            {
                Renamed++;
            }
        }
    }

    private string AlternatePath(string path, Output output)
    {
        var (item, track) = output.Order;
        var extension = Path.GetExtension(path);
        var stem = path[..^extension.Length];
        var suffix = track == 0 ? $"~{item + 1}" : $"~{item + 1}-{track + 1}";
        for (var attempt = 1; ; attempt++)
        {
            var candidate = attempt == 1 ? $"{stem}{suffix}{extension}" : $"{stem}{suffix}_{attempt}{extension}";
            if (!_files.ContainsKey(candidate) && !Path.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private void ProtectSource(string path)
    {
        if (sourceFolder is null || !File.Exists(path))
        {
            return;
        }

        var relative = Path.GetRelativePath(sourceFolder, path);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException($"Refusing to overwrite a source resource: {relative}");
        }
    }
}

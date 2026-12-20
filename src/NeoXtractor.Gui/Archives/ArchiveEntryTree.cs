using NeoXtractor.Gui.Models;

namespace NeoXtractor.Gui.Archives;

internal sealed class ArchiveEntryTree
{
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closedDuringSearch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArchiveDirectoryRow> _directories = new(StringComparer.Ordinal);
    private readonly List<ArchiveDirectoryRow> _parentsFirst = [];
    private ArchiveDirectoryRow _root = new("", "", 0);
    private string _search = string.Empty;

    public void Reset()
    {
        _open.Clear();
        _closedDuringSearch.Clear();
        _search = string.Empty;
        ClearIndex();
    }

    public void ClearIndex()
    {
        _directories.Clear();
        _parentsFirst.Clear();
        _root = new ArchiveDirectoryRow("", "", 0);
    }

    public void Refresh(List<EntryRow> rows, string search, bool pathsChanged)
    {
        if (_search != search)
        {
            _closedDuringSearch.Clear();
            _search = search;
        }
        if (pathsChanged)
        {
            BuildIndex(rows);
        }

        // Children are created after their parents, so a single reverse pass propagates matches.
        for (var i = _parentsFirst.Count - 1; i >= 0; i--)
        {
            var folder = _parentsFirst[i];
            folder.HasMatches = folder.Files.Exists(static file => file.IsVisible)
                || folder.Directories.Exists(static child => child.HasMatches);
            if (folder.HasMatches)
            {
                folder.IsExpanded = IsExpanded(folder.Path);
            }
        }
    }

    private void BuildIndex(List<EntryRow> rows)
    {
        ClearIndex();
        foreach (var file in rows)
        {
            var nameHasPath = file.DisplayName.AsSpan().IndexOfAny('/', '\\') >= 0;
            var source = nameHasPath ? file.DisplayName : file.IndexedName;
            if (!nameHasPath && source.AsSpan().IndexOfAny('/', '\\') < 0)
            {
                file.SetTreeDisplay(file.DisplayName, 0);
                file.ParentDirectory = _root;
                _root.Files.Add(file);
                continue;
            }

            var path = source.Replace('\\', '/').AsSpan().Trim('/');
            var directory = _root;
            var depth = 0;
            var lookup = _directories.GetAlternateLookup<ReadOnlySpan<char>>();
            var normalized = true;
            var start = 0;
            int offset;
            while ((offset = path[start..].IndexOf('/')) >= 0)
            {
                var part = path.Slice(start, offset);
                var end = start + offset;
                start = end + 1;
                if (part.IsEmpty || part.SequenceEqual("."))
                {
                    normalized = false;
                    continue;
                }

                var key = normalized ? path[..end] :
                    directory.Path.Length == 0 ? part : $"{directory.Path}/{part}";
                if (!lookup.TryGetValue(key, out var child))
                {
                    var fullName = key.ToString();
                    child = new ArchiveDirectoryRow(part.ToString(), fullName, depth);
                    child.Parent = directory;
                    _directories.Add(fullName, child);
                    _parentsFirst.Add(child);
                    directory.Directories.Add(child);
                }
                directory = child;
                depth++;
            }

            var name = nameHasPath && !path.IsEmpty ? path[start..].ToString() : file.DisplayName;
            file.SetTreeDisplay(name, depth);
            file.ParentDirectory = directory;
            directory.Files.Add(file);
        }

        for (var i = _parentsFirst.Count - 1; i >= 0; i--)
        {
            var folder = _parentsFirst[i];
            folder.TotalFiles = folder.Files.Count + folder.Directories.Sum(child => child.TotalFiles);
            folder.CheckedFiles = folder.Files.Count(file => file.IsChecked) + folder.Directories.Sum(child => child.CheckedFiles);
        }
        _root.TotalFiles = _root.Files.Count + _root.Directories.Sum(child => child.TotalFiles);
        _root.CheckedFiles = _root.Files.Count(file => file.IsChecked) + _root.Directories.Sum(child => child.CheckedFiles);
        SortChildren(_root);
        foreach (var folder in _parentsFirst)
        {
            SortChildren(folder);
        }

        static void SortChildren(ArchiveDirectoryRow parent) =>
            parent.Directories.Sort(static (left, right) =>
            {
                var order = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
                return order != 0 ? order : StringComparer.Ordinal.Compare(left.Name, right.Name);
            });
    }

    public ArchiveDirectoryRow? FindDirectory(string path) =>
        _directories.GetValueOrDefault(path) is { HasMatches: true } folder ? folder : null;

    public bool SetExpanded(ArchiveDirectoryRow folder, bool expanded)
    {
        if (!ReferenceEquals(FindDirectory(folder.Path), folder) || folder.IsExpanded == expanded)
        {
            return false;
        }

        if (IsSearching)
        {
            if (expanded)
            {
                _closedDuringSearch.Remove(folder.Path);
            }
            else
            {
                _closedDuringSearch.Add(folder.Path);
            }
        }
        else if (expanded)
        {
            _open.Add(folder.Path);
        }
        else
        {
            _open.Remove(folder.Path);
        }

        folder.IsExpanded = expanded;
        return true;
    }

    public List<object> VisibleItems(int matches)
    {
        var items = new List<object>(Math.Min(matches, _root.Files.Count) + _root.Directories.Count);
        var pending = new Stack<(ArchiveDirectoryRow Folder, int NextChild)>();
        pending.Push((_root, 0));
        while (pending.TryPop(out var frame))
        {
            var (folder, index) = frame;
            if (index < folder.Directories.Count)
            {
                var child = folder.Directories[index];
                pending.Push((folder, index + 1));
                if (child.HasMatches)
                {
                    items.Add(child);
                    if (child.IsExpanded)
                    {
                        pending.Push((child, 0));
                    }
                }
                continue;
            }

            foreach (var file in folder.Files)
            {
                if (file.IsVisible)
                {
                    items.Add(file);
                }
            }
        }
        return items;
    }

    public static IEnumerable<EntryRow> AllFiles(ArchiveDirectoryRow folder)
    {
        var pending = new Stack<ArchiveDirectoryRow>();
        pending.Push(folder);
        while (pending.TryPop(out var current))
        {
            foreach (var file in current.Files) yield return file;
            foreach (var child in current.Directories) pending.Push(child);
        }
    }

    public List<EntryRow> SelectedFiles(IEnumerable<object> selection)
    {
        var files = new HashSet<EntryRow>();
        var visited = new HashSet<ArchiveDirectoryRow>();
        foreach (var item in selection)
        {
            if (item is EntryRow selected)
            {
                files.Add(selected);
                continue;
            }
            if (item is not ArchiveDirectoryRow folder || FindDirectory(folder.Path) is not { } current)
            {
                continue;
            }

            var pending = new Stack<ArchiveDirectoryRow>();
            pending.Push(current);
            while (pending.TryPop(out var directory))
            {
                if (!visited.Add(directory))
                {
                    continue;
                }
                foreach (var file in directory.Files)
                {
                    if (file.IsVisible)
                    {
                        files.Add(file);
                    }
                }
                foreach (var child in directory.Directories)
                {
                    if (child.HasMatches)
                    {
                        pending.Push(child);
                    }
                }
            }
        }
        return files.OrderBy(file => file.Row).ToList();
    }

    private bool IsSearching => _search.Length != 0;

    private bool IsExpanded(string path) =>
        IsSearching ? !_closedDuringSearch.Contains(path) : _open.Contains(path);
}

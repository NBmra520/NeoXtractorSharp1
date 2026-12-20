using System.ComponentModel;
using System.Runtime.CompilerServices;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mapping;
using NeoXtractor.Gui.Archives;
using NeoXtractor.Gui.Filter;
using NeoXtractor.Gui.Models;
using NeoXtractor.Gui.Utils;

namespace NeoXtractor.Gui.ViewModels;

/// <summary>Owns the entry rows, filter and folder projection for the active archive.</summary>
internal sealed class ArchiveListViewModel : INotifyPropertyChanged
{
    private const string AllCategories = "All";
    private readonly List<EntryRow> _rows = [];
    private readonly List<EntryRow> _matches = [];
    private readonly HashSet<EntryRow> _checked = [];
    private readonly ArchiveEntryTree _tree = new();
    private readonly ArchiveEntryFilter _filter = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? FiltersChanged;

    public IReadOnlyList<string> Categories { get; } =
    [
        AllCategories,
        ArchiveEntryCategories.Mesh,
        ArchiveEntryCategories.Texture,
        ArchiveEntryCategories.Character,
        ArchiveEntryCategories.Bank,
        ArchiveEntryCategories.Skin,
        ArchiveEntryCategories.Xml,
        ArchiveEntryCategories.Csb,
        ArchiveEntryCategories.Other,
    ];

    public string SearchText
    {
        get => _filter.FilterString;
        set => UpdateFilter(_filter.FilterString, value ?? string.Empty, text => _filter.FilterString = text);
    }

    public bool IncludeBinary
    {
        get => _filter.IncludeBinary;
        set => UpdateFilter(_filter.IncludeBinary, value, include => _filter.IncludeBinary = include);
    }

    public bool IncludeText
    {
        get => _filter.IncludeText;
        set => UpdateFilter(_filter.IncludeText, value, include => _filter.IncludeText = include);
    }

    public bool IncludeSlot
    {
        get => _filter.IncludeSlot;
        set => UpdateFilter(_filter.IncludeSlot, value, include => _filter.IncludeSlot = include);
    }

    public string SelectedCategory
    {
        get => _filter.FilterType ?? AllCategories;
        set => UpdateFilter(_filter.FilterType, value == AllCategories ? null : value, category =>
        {
            _filter.FilterType = category;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMeshFilterSelected)));
        });
    }

    public bool IsMeshFilterSelected => _filter.FilterType == ArchiveEntryCategories.Mesh;

    public bool MeshBipedHead
    {
        get => _filter.MeshBipedHead;
        set => UpdateFilter(_filter.MeshBipedHead, value, enabled => _filter.MeshBipedHead = enabled);
    }

    public string FilterOptionsLabel
    {
        get
        {
            var count = (IncludeBinary ? 0 : 1) + (IncludeText ? 0 : 1) + (IncludeSlot ? 0 : 1)
                + (_filter.RequiresBipedHead ? 1 : 0);
            return count == 0 ? "Filters" : $"Filters · {count}";
        }
    }

    public IReadOnlyList<EntryRow> Rows => _rows;
    public int CheckedCount => _checked.Count;
    public IEnumerable<EntryRow> CheckedRows => _checked.OrderBy(row => row.Row);

    public void SetChecked(IEnumerable<EntryRow> rows, bool value)
    {
        foreach (var row in rows)
        {
            if (!Contains(row) || row.IsChecked == value) continue;
            row.IsChecked = value;
            if (value) _checked.Add(row);
            else _checked.Remove(row);
            for (var folder = row.ParentDirectory; folder is not null; folder = folder.Parent)
                folder.CheckedFiles += value ? 1 : -1;
        }
    }

    public void SetFolderChecked(ArchiveDirectoryRow folder, bool value) =>
        SetChecked(ArchiveEntryTree.AllFiles(folder), value);

    public void ClearChecked() => SetChecked(_checked.ToArray(), false);


    public IReadOnlyList<EntryRow> Matches => _matches;

    public bool RequiresContent => _filter.RequiresContent;

    public bool NeedsContentToFilter(EntryRow row) =>
        row.Entry is null && _filter.NeedsContent(row);

    public bool MatchesCurrentFilter(EntryRow row, bool hasBipedHead) =>
        _filter.IsVisible(row, hasBipedHead);

    public void SetEntries(IArchiveReader? archive, GameConfig? config)
    {
        _checked.Clear();
        _rows.Clear();
        _matches.Clear();
        _tree.ClearIndex();
        if (archive is null)
        {
            return;
        }

        _rows.EnsureCapacity(archive.FileCount);
        _matches.EnsureCapacity(archive.FileCount);
        foreach (var handle in archive.EnumerateEntries())
        {
            var info = handle.Info;
            _rows.Add(new EntryRow
            {
                Row = _rows.Count,
                Handle = handle,
                IndexedName = info.Filename,
                IndexedLooseFile = info.IsLooseFile,
                DisplayName = NpkUtil.GetFilenameInConfig(config, info),
            });
        }
    }

    public bool Contains(EntryRow row) =>
        row.Row >= 0 && row.Row < _rows.Count && ReferenceEquals(_rows[row.Row], row);

    public void ApplyCachedEntry(int index, GameConfig? config, IWwiseMapping? mapping)
    {
        if (index < 0 || index >= _rows.Count)
        {
            return;
        }

        var row = _rows[index];
        if (row.Handle.FindCached() is not { } entry)
        {
            return;
        }

        row.Entry = entry;
        row.IsLoaded = true;
        row.IsError = entry.GetLoadError() is not null;
        row.IsEncrypted = entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Encrypted);

        var info = row.Handle.Info;
        row.IndexedName = info.Filename;
        row.DisplayName = NpkUtil.GetFilenameInConfig(config, info, entry);
        if (mapping?.LabelForMd5(info.IndexHash) is { Length: > 0 } label)
        {
            row.DisplayName = label;
        }
    }

    public void Refresh(IReadOnlySet<ArchiveEntry>? bipedHeadEntries)
    {
        _matches.Clear();
        var pathsChanged = false;
        foreach (var row in _rows)
        {
            pathsChanged |= row.TreePathChanged;
            var hasBipedHead = _filter.RequiresBipedHead && row.Entry is { } entry && bipedHeadEntries?.Contains(entry) == true;
            row.IsVisible = _filter.IsVisible(row, hasBipedHead);
            if (row.IsVisible)
            {
                _matches.Add(row);
            }
        }

        _tree.Refresh(_rows, _filter.FilterString, pathsChanged);
    }

    public List<object> VisibleItems() => _tree.VisibleItems(_matches.Count);

    public List<EntryRow> SelectedFiles(IEnumerable<object> selection) => _tree.SelectedFiles(selection);

    public object? RemapSelection(object item) =>
        item is ArchiveDirectoryRow folder ? _tree.FindDirectory(folder.Path) : item;

    public bool SetExpanded(ArchiveDirectoryRow folder, bool expanded) => _tree.SetExpanded(folder, expanded);

    public void Reset()
    {
        _checked.Clear();
        _tree.Reset();
        _matches.Clear();
        _rows.Clear();
    }

    private void UpdateFilter<T>(T current, T value, Action<T> apply, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        apply(value);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FilterOptionsLabel)));
        FiltersChanged?.Invoke();
    }
}

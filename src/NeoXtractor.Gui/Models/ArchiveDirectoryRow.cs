using System.ComponentModel;
using Avalonia;
using Avalonia.Media;

namespace NeoXtractor.Gui.Models;

public sealed class ArchiveDirectoryRow : INotifyPropertyChanged
{
    private static readonly Geometry CollapsedIcon = Geometry.Parse("M5,3 L11,8 L5,13 Z");
    private static readonly Geometry ExpandedIcon = Geometry.Parse("M3,5 L13,5 L8,11 Z");

    internal ArchiveDirectoryRow(string name, string path, int depth)
    {
        Name = name;
        Path = path;
        Indent = new Thickness(depth * 16, 0, 0, 0);
    }

    internal ArchiveDirectoryRow? Parent { get; set; }
    internal int TotalFiles { get; set; }
    private int _checkedFiles;
    internal int CheckedFiles
    {
        get => _checkedFiles;
        set
        {
            if (_checkedFiles == value) return;
            _checkedFiles = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }
    public bool? IsChecked => CheckedFiles == 0 ? false : CheckedFiles == TotalFiles ? true : null;

    public string Name { get; }
    public string Path { get; }
    public Thickness Indent { get; }
    public Geometry ExpanderIcon => IsExpanded ? ExpandedIcon : CollapsedIcon;

    private bool _isExpanded;
    internal bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpanderIcon)));
            }
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal bool HasMatches { get; set; }
    internal List<ArchiveDirectoryRow> Directories { get; } = [];
    internal List<EntryRow> Files { get; } = [];
}

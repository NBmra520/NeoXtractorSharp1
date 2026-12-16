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

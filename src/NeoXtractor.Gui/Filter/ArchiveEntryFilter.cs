using System.Text;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Formats;
using NeoXtractor.Gui.Models;

namespace NeoXtractor.Gui.Filter;

/// <summary>Visibility rules for archive entries.</summary>
public sealed class ArchiveEntryFilter
{
    public string FilterString { get; set; } = string.Empty;

    public string? FilterType { get; set; }

    public bool IncludeText { get; set; } = true;

    public bool IncludeBinary { get; set; } = true;

    public bool IncludeSlot { get; set; } = true;

    public bool MeshBipedHead { get; set; }

    internal bool RequiresContent => RequiresBipedHead || IncludeBinary != IncludeText;

    internal bool RequiresBipedHead => FilterType == ArchiveEntryCategories.Mesh && MeshBipedHead;

    public bool IsVisible(EntryRow row) =>
        MatchesMetadata(row) && (!RequiresBipedHead ||
            (row.Entry is { } entry && ContainsBipedHead(entry.Data)));

    internal bool IsVisible(EntryRow row, bool hasBipedHead) =>
        MatchesMetadata(row) && (!RequiresBipedHead || hasBipedHead);

    internal bool NeedsContent(EntryRow row)
    {
        if (!RequiresContent || (!IncludeSlot && row.IndexedLooseFile) || !MatchesPathAndCategory(row))
        {
            return false;
        }

        return RequiresBipedHead || (!row.IndexedLooseFile && IncludeBinary != IncludeText);
    }

    private bool MatchesMetadata(EntryRow row)
    {
        var entry = row.Entry;
        var isSlot = entry?.IsLooseFile == true || row.IndexedLooseFile;

        if (isSlot)
        {
            if (!IncludeSlot)
            {
                return false;
            }
        }
        else
        {
            if (!IncludeText && !IncludeBinary)
            {
                return false;
            }

            if (IncludeText != IncludeBinary)
            {
                var isText = entry is not null && entry.DataFlags.HasFlag(ArchiveEntryDataFlags.Text);
                if ((IncludeText && !isText) || (IncludeBinary && isText))
                {
                    return false;
                }
            }
        }

        return MatchesPathAndCategory(row);
    }

    private bool MatchesPathAndCategory(EntryRow row)
    {
        if (FilterString.Length > 0 &&
            !row.DisplayName.Contains(FilterString, StringComparison.OrdinalIgnoreCase) &&
            (ReferenceEquals(row.DisplayName, row.IndexedName) ||
             !row.IndexedName.Contains(FilterString, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (FilterType is null)
        {
            return true;
        }

        var category = row.Entry?.Category;
        if (category is null || category == ArchiveEntryCategories.Other)
        {
            var extension = Path.GetExtension(row.DisplayName).TrimStart('.');
            if (extension.Length == 0)
            {
                extension = Path.GetExtension(row.IndexedName).TrimStart('.');
            }
            category = Detection.GetFileCategory(extension);
        }

        return string.Equals(FilterType, category, StringComparison.Ordinal);
    }

    internal static bool ContainsBipedHead(ReadOnlySpan<byte> data)
    {
        var marker = "biped head"u8;
        while (data.Length >= marker.Length)
        {
            var start = data[..(data.Length - marker.Length + 1)].IndexOfAny((byte)'b', (byte)'B');
            if (start < 0)
            {
                return false;
            }

            if (Ascii.EqualsIgnoreCase(data.Slice(start, marker.Length), marker))
            {
                return true;
            }

            data = data[(start + 1)..];
        }

        return false;
    }

    public static bool RansackAgent(byte[] data, string search)
    {
        if (data.Length == 0)
        {
            return false;
        }
        var text = Encoding.UTF8.GetString(data).ToLowerInvariant();
        return text.Contains(search, StringComparison.Ordinal);
    }
}

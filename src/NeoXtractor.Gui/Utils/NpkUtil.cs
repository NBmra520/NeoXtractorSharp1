using NeoXtractor.Core;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Gui.Utils;

/// <summary>Formatting and naming helpers (core/utils.py).</summary>
public static class NpkUtil
{
    public static string FormatBytes(long numBytes)
    {
        if (numBytes < 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var size = (double)numBytes;
        var unitIndex = 0;
        while (size >= 1024.0 && unitIndex < units.Length - 1)
        {
            size /= 1024.0;
            unitIndex += 1;
        }

        return unitIndex == 0
            ? $"{(int)size} {units[unitIndex]}"
            : $"{size:F2} {units[unitIndex]}";
    }

    public static string GetFilenameInConfig(GameConfig? config, ArchiveEntryInfo index, ArchiveEntry? entry = null)
    {
        var signatureKey = $"0x{index.Signature:x}";
        if (config is not null && config.EntrySignatureNameMap.TryGetValue(signatureKey, out var baseName))
        {
            return entry is null ? baseName : $"{baseName}.{entry.Extension}";
        }

        return NeoXtractor.Core.Audio.AudioBank.ResolveWemPath(entry?.Filename ?? index.Filename, config?.GameId);
    }
}

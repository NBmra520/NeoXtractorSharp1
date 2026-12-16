namespace NeoXtractor.Core.Archives;

/// <summary>Converts an archive entry name to portable, relative output components.</summary>
public static class ArchiveExportPath
{
    private const string ReservedCharacters = "<>:\"|?*";

    internal static string SelectFilename(string filename, bool hasDecodedView, string? decodedExtension,
        string sourceExtension, bool decoded)
    {
        if (!hasDecodedView || (decoded && decodedExtension is null))
        {
            return filename;
        }

        var existing = Path.GetExtension(filename);
        var extension = decoded ? decodedExtension
            : sourceExtension.Length > 0 ? sourceExtension
            : decodedExtension ?? existing.TrimStart('.');
        if (!decoded && string.IsNullOrEmpty(extension))
        {
            return filename;
        }
        if (existing.Length == 0)
        {
            return $"{filename}.{extension}";
        }
        var stem = Path.Combine(Path.GetDirectoryName(filename) ?? string.Empty, Path.GetFileNameWithoutExtension(filename));
        return $"{stem}.{extension}";
    }

    public static string FromEntryName(string name, string fallback = "_")
    {
        var parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != ".")
            .Select(SanitizeComponent)
            .ToArray();
        return parts.Length == 0 ? SanitizeComponent(fallback) : Path.Combine(parts);
    }

    private static string SanitizeComponent(string component)
    {
        var name = string.Concat(component.Select(character =>
            char.IsControl(character) || character is '/' or '\\' || ReservedCharacters.Contains(character) ? '_' : character))
            .TrimEnd(' ', '.');
        if (name.Length == 0)
        {
            return "_";
        }

        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return IsDeviceName(stem) ? "_" + name : name;
    }

    private static bool IsDeviceName(string stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                             stem.StartsWith("LPT", StringComparison.Ordinal)) &&
         stem[3] is (>= '1' and <= '9') or '¹' or '²' or '³');
}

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
        if (name.AsSpan().IndexOfAny('/', '\\') < 0)
        {
            return SanitizeComponent(name is "" or "." ? fallback : name);
        }

        var parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var count = 0;
        foreach (var part in parts)
        {
            if (part != ".")
            {
                parts[count++] = SanitizeComponent(part);
            }
        }
        return count == 0 ? SanitizeComponent(fallback) : Path.Combine(parts.AsSpan(0, count));
    }

    private static string SanitizeComponent(string component)
    {
        var name = component.TrimEnd(' ', '.');
        if (name.Length == 0)
        {
            return "_";
        }

        foreach (var character in name)
        {
            if (IsReserved(character))
            {
                name = string.Create(name.Length, name, static (destination, source) =>
                {
                    for (var i = 0; i < source.Length; i++)
                    {
                        destination[i] = IsReserved(source[i]) ? '_' : source[i];
                    }
                });
                break;
            }
        }

        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd(' ');
        return stem.Length is 3 or 4 or 6 or 7 && IsDeviceName(stem.ToString().ToUpperInvariant())
            ? "_" + name
            : name;
    }

    private static bool IsReserved(char character) =>
        char.IsControl(character) || character is '/' or '\\' || ReservedCharacters.Contains(character);

    private static bool IsDeviceName(string stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                             stem.StartsWith("LPT", StringComparison.Ordinal)) &&
         stem[3] is (>= '1' and <= '9') or '¹' or '²' or '³');
}

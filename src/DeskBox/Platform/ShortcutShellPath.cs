namespace DeskBox.Platform;

internal static class ShortcutShellPath
{
    private static readonly char[] s_invalidComponentChars = Path.GetInvalidFileNameChars();

    internal static string Unquote(string value)
    {
        if (value.StartsWith(@"\\?\", StringComparison.Ordinal)) return value;
        string trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1] : trimmed;
    }

    internal static bool IsExtendedDrive(string path) =>
        path.Length >= 7 && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
        char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\';

    internal static string NormalizePrefix(string path)
    {
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        bool unc = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
        if (!unc && !IsExtendedDrive(path)) return path;
        string suffix = path[(unc ? 8 : 7)..];
        if (suffix.Length == 0) return unc ? path : path[4..];
        string[] parts = (suffix.EndsWith('\\') ? suffix[..^1] : suffix).Split('\\');
        if ((unc && parts.Length < 2) || !parts.All(IsOrdinaryComponent)) return path;
        return unc ? @"\\" + suffix : path[4..];
    }

    private static bool IsOrdinaryComponent(string part)
    {
        if (part.Length == 0 || part[^1] is '.' or ' ' || part.IndexOfAny(s_invalidComponentChars) >= 0)
            return false;
        for (int i = 0; i < part.Length; i++)
        {
            if (!char.IsSurrogate(part[i])) continue;
            if (!char.IsSurrogatePair(part, i)) return false;
            i++;
        }
        int dot = part.IndexOf('.');
        string stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "NUL" or "AUX" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "123456789¹²³".Contains(stem[3]));
    }
}

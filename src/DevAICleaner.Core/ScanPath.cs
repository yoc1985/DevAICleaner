using System.Globalization;

namespace DevAICleaner.Core;

// Explicit Windows DOS syntax. This pass only rejects ambiguity; containment requires handle validation.
internal readonly record struct ScanPath(string Value, string[] Parts)
{
    internal const int MaxLength = 1024;
    internal const int MaxDepth = 64;
    internal string Drive => Value[..3];

    internal static bool TryParse(string? path, bool allowVolume, out ScanPath result)
    {
        result = default;
        if (path is null || path.Length is < 3 or > MaxLength || !char.IsAsciiLetter(path[0])
            || path[1] != ':' || path[2] != '\\')
            return false;
        if (path.Length > 3 && path[^1] == '\\')
            path = path[..^1];
        var parts = path.Length == 3 ? [] : path[3..].Split('\\');
        if ((!allowVolume && parts.Length == 0) || parts.Length > MaxDepth || parts.Any(part => !ValidName(part)))
            return false;
        result = new(char.ToUpperInvariant(path[0]) + path[1..], parts);
        return true;
    }

    internal static bool ValidName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is ' ' or '.' || name[0] == ' ')
            return false;
        foreach (var ch in name)
        {
            if (ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '~'
                || char.IsControl(ch) || char.IsSurrogate(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                return false;
        }

        var deviceStem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return deviceStem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(deviceStem.Length == 4 && (deviceStem.StartsWith("COM", StringComparison.Ordinal)
                || deviceStem.StartsWith("LPT", StringComparison.Ordinal))
                && deviceStem[^1] is >= '0' and <= '9' or '¹' or '²' or '³');
    }
}

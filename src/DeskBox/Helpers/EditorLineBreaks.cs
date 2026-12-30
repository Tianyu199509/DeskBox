using System.Text;

namespace DeskBox.Helpers;

/// <summary>
/// WinUI multiline TextBox exposes paragraph breaks as CR, including when it
/// received LF/CRLF Markdown. Treat that as a presentation detail. An
/// unchanged editor must round-trip exactly, even for mixed legacy input.
/// </summary>
internal static class EditorLineBreaks
{
    internal static bool MatchesProjection(string displayed, string? assigned)
    {
        if (string.Equals(displayed, assigned, StringComparison.Ordinal)) return true;
        if (string.IsNullOrEmpty(assigned) || displayed.Length == 0 ||
            !displayed.AsSpan().ContainsAny('\r', '\n') || !assigned.AsSpan().ContainsAny('\r', '\n')) return false;
        // TextBox can expose LF and CRLF as CR. Compare without allocating
        // normalized copies of a long Markdown note on every key press.
        int a = 0, b = 0;
        while (a < displayed.Length && b < assigned.Length)
        {
            if (Next(displayed, ref a) != Next(assigned, ref b)) return false;
        }
        return a == displayed.Length && b == assigned.Length;

        static char Next(string text, ref int index)
        {
            char ch = text[index++];
            if (ch != '\r') return ch;
            if (index < text.Length && text[index] == '\n') index++;
            return '\n';
        }
    }

    internal static string Restore(string value, string? baseline = null)
    {
        if (string.Equals(value, baseline, StringComparison.Ordinal)) return value;
        string normalized = Canonical(value);
        if (string.IsNullOrEmpty(baseline) || !baseline.Contains('\r')) return normalized;
        if (Canonical(baseline) == normalized) return baseline;
        if (!normalized.Contains('\n')) return normalized;

        // Reuse each existing separator. Added lines follow the last observed
        // style. Spaces, indentation, empty paragraphs and the final newline
        // pass through unchanged.
        var restored = new StringBuilder(normalized.Length);
        ReadOnlySpan<char> old = baseline.AsSpan();
        ReadOnlySpan<char> rest = normalized.AsSpan();
        string separator = "\n";
        int split;
        while ((split = rest.IndexOf('\n')) >= 0)
        {
            int original = old.IndexOfAny('\r', '\n');
            if (original >= 0)
            {
                separator = old[original] == '\n' ? "\n" :
                    original + 1 < old.Length && old[original + 1] == '\n' ? "\r\n" : "\r";
                old = old[(original + separator.Length)..];
            }
            else old = default;
            restored.Append(rest[..split]).Append(separator);
            rest = rest[(split + 1)..];
        }
        return restored.Append(rest).ToString();
    }

    private static string Canonical(string source) => source.Contains('\r')
        ? source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n') : source;
}

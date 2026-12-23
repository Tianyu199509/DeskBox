using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

internal static class UpdateNotesPreview
{
    public static string Create(AppUpdateManifest manifest, string locale)
    {
        string text = manifest.GetLocalizedSummary(locale);
        if (string.IsNullOrWhiteSpace(text))
        {
            text = manifest.GetLocalizedReleaseNotes(locale);
        }

        // Parse just the beginning for the two-line preview. The full
        // Markdown document is rendered on demand.
        var blocks = SimpleMarkdownRenderer.Parse(text[..Math.Min(text.Length, 2048)]);
        var first = blocks.FirstOrDefault(b => b.Kind is SimpleMarkdownBlockKind.ListItem or SimpleMarkdownBlockKind.Paragraph)
            ?? blocks.FirstOrDefault(b => b.Inlines.Count != 0);
        if (first is null)
        {
            return string.Empty;
        }

        string plain = string.Concat(first.Inlines.Select(inline => inline.Text)).Trim();
        // Don't break a version number at a decimal point.
        for (int i = 0; i < plain.Length; i++)
        {
            if (plain[i] is '。' or '！' or '？' or '।' ||
                (plain[i] is '.' or '!' or '?' && i + 1 < plain.Length && char.IsWhiteSpace(plain[i + 1])))
            {
                return plain[..(i + 1)];
            }
        }
        return plain;
    }
}

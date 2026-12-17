using System.Globalization;
using DeskBox.Models;

namespace DeskBox.Services;

internal enum ExplorerView { Icons, List, Details, Tiles, Content }
internal enum FileGrouping { None, Name, DateModified, Type, Size }

internal sealed record FileSectionData(string Key, string Title, WidgetItem[] Members);

internal static class ExplorerGrouping
{
    internal static readonly int[] Presets = [56, 48, 32, 24];

    internal static IReadOnlyList<FileSectionData> Partition(IEnumerable<WidgetItem> items,
        FileGrouping mode, bool descending, DateTime today, Func<string, string> t)
    {
        var groups = items.GroupBy(item => Classify(item, mode, today.Date, t));
        var ordered = descending
            ? groups.OrderByDescending(g => g.Key.Sort, StringComparer.CurrentCultureIgnoreCase)
            : groups.OrderBy(g => g.Key.Sort, StringComparer.CurrentCultureIgnoreCase);
        return ordered.Select(g => new FileSectionData(g.Key.Sort, g.Key.Title, g.ToArray())).ToArray();
    }

    private static (string Sort, string Title) Classify(WidgetItem item, FileGrouping by,
        DateTime today, Func<string, string> t)
    {
        if (item is DeskBox.ViewModels.WidgetStackItem)
            return ("00", t("Settings.FileStacks.Title"));
        if (by == FileGrouping.DateModified)
        {
            var day = item.LastModified.Date;
            var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            int sinceStart = ((int)today.DayOfWeek - (int)first + 7) % 7;
            if (day >= today) return ("10", t("ExplorerMenu.Today"));
            if (day == today.AddDays(-1)) return ("11", t("ExplorerMenu.Yesterday"));
            if (day >= today.AddDays(-sinceStart)) return ("12", t("ExplorerMenu.Week"));
            if (day >= today.AddDays(-sinceStart - 7)) return ("13", t("ExplorerMenu.LastWeek"));
            return ("14", t("ExplorerMenu.Older"));
        }
        if (by == FileGrouping.Name)
        {
            string first = string.IsNullOrEmpty(item.Name) ? "#" :
                StringInfo.GetNextTextElement(item.Name).ToUpper(CultureInfo.CurrentCulture);
            if (char.IsDigit(first[0])) return ("10", "0–9");
            if (!char.IsLetter(first[0])) return ("11", "#");
            return ("20" + first, first);
        }
        if (item.IsFolder) return ("01", t("Common.NewFolder"));
        if (by == FileGrouping.Size)
        {
            return item.FileSize switch
            {
                <= 0 => ("10", "0 B"),
                < 1024 * 1024 => ("11", "< 1 MB"),
                < 100 * 1024 * 1024 => ("12", "1 MB – 100 MB"),
                < 1024L * 1024 * 1024 => ("13", "100 MB – 1 GB"),
                _ => ("14", "≥ 1 GB")
            };
        }
        string ext = Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant();
        return ("20" + ext, ext.Length == 0 ? t("ExplorerMenu.NoExtension") : ext);
    }
}

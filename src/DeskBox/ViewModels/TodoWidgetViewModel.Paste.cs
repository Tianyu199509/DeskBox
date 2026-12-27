using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    internal static List<(string Text, bool IsCompleted)> ParsePasteRows(string text, int limit = 500)
    {
        var lines = new List<(string Text, bool IsCompleted)>();
        if (limit <= 0) return lines;
        char fence = '\0';
        int fenceLength = 0;
        foreach (ReadOnlySpan<char> raw in text.AsSpan().EnumerateLines())
        {
            var trimmed = raw.Trim();
            if (trimmed.IsEmpty) continue;
            if (trimmed[0] is '`' or '~')
            {
                int n = 0;
                while (n < trimmed.Length && trimmed[n] == trimmed[0]) n++;
                if (n >= 3)
                {
                    if (fence == '\0') { fence = trimmed[0]; fenceLength = n; }
                    else if (fence == trimmed[0] && n >= fenceLength && trimmed[n..].Trim().IsEmpty) fence = '\0';
                    continue;
                }
            }
            if (fence != '\0') continue;
            var (value,done) = StripPastedTaskPrefix(trimmed.ToString());
            if (!string.IsNullOrWhiteSpace(value)) lines.Add((value,done));
            if (lines.Count == limit) break;
        }
        return lines;
    }

    internal async Task<TodoItemViewModel?> AddPastedGroupAsync(string source, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var rows = ParsePasteRows(source,501);
        if (rows.Count is 0 or > 500) return null;
        var now = CurrentUtcNow;
        var candidate = new TodoItem
        {
            Text = title.Trim(), CreatedAt = now, UpdatedAt = now, HasDueTime = false,
            DueDate = ContextDate,
            IsImportant = SelectedFilter == TodoFilter.Important,
            ColorMarker = MapColorFilterToMarker(SelectedColorFilter), Notes = source,
            Steps = rows.Select((s,i) => new TodoStep { Text=s.Text, IsCompleted=s.IsCompleted, SortOrder=i }).ToList()
        };
        return (await CommitNewItemsAsync([candidate],_localizationService.T("Todo.Dropped"))).SingleOrDefault();
    }
}

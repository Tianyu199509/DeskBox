using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.Services;

internal readonly record struct SearchQuickCreate(
    WidgetKind Kind, string Body, TodoScheduleDraft Schedule, string? Prefix)
{
    internal static bool IsEnabled(AppSettings settings, WidgetKind kind, bool explicitPrefix = true)
    {
        bool enabled = kind switch
        {
            WidgetKind.Todo => settings.Search.SearchQuickCreateTodoEnabled,
            WidgetKind.QuickCapture => settings.Search.SearchQuickCreateNoteEnabled,
            _ => false
        };

        return enabled && (FeatureWidgetSettings.IsEnabled(settings, kind) ||
            (explicitPrefix && !settings.WidgetLayout.FeatureWidgetEnabledStates.ContainsKey(kind.ToString())));
    }

    // Called once on committed input, never on the body of an existing draft.
    internal static SearchQuickCreate? Begin(string input, AppSettings settings, bool suppressNaturalTodo)
    {
        if (SearchQuerySyntaxParser.IsQuotedQuickInput(input)) return null;
        var prefix = SearchQuerySyntaxParser.SplitQuickCreateInput(input, out string body);
        if (!prefix.HasValue)
        {
            if (suppressNaturalTodo || !settings.Todo.TodoRecognizeTime ||
                !TodoNaturalDateParser.HasRequest(input) || SearchQuerySyntaxParser.Parse(input).HasScopeFilter)
                return null;
        }

        var kind = prefix ?? WidgetKind.Todo;
        if (!IsEnabled(settings, kind)) return null;
        var schedule = new TodoScheduleDraft();
        if (kind == WidgetKind.Todo)
        {
            schedule.Update(body, DateTimeOffset.Now, settings.Todo);
            if (!prefix.HasValue && !schedule.Current.ShouldLatch) return null;
        }
        // Capture exactly the delimiter the editor consumed, including a full-width
        // symbol, original casing or intervening spaces. The body can still change.
        return new(kind, body, schedule, prefix.HasValue ? input[..^body.Length] : null);
    }

    // The quotes travel with the query through history, paging and popup handoff.
    // Only the explicit search button may turn an active draft into provider input.
    internal static string? LiteralQuery(string? prefix, string body) =>
        string.IsNullOrEmpty(prefix) ? null : $"\"{prefix}{body}\"";

    internal static bool CanSave(WidgetKind kind, string? body, TodoScheduleDraft schedule) =>
        !string.IsNullOrWhiteSpace(body) && (kind != WidgetKind.Todo || schedule.Current.CanSave);

    internal static string Command(WidgetKind kind, string body, bool openAfterSave) =>
        (kind == WidgetKind.Todo ? "quick-todo" : "quick-note") +
        (openAfterSave ? "-open:" : ":") + body.Trim();

    internal static string TitleKey(bool todo) =>
        todo ? "Search.QuickCreate.BadgeTodo" : "Search.QuickCreate.BadgeNote";

    internal static string SaveKey(bool todo) =>
        todo ? "Search.QuickCreate.CmdSaveTodo" : "Search.QuickCreate.CmdSaveNote";

    internal static string SaveAndOpenKey(bool todo) =>
        todo ? "Search.QuickCreate.CmdSaveAndOpenTodo" : "Search.QuickCreate.CmdSaveAndOpenNote";
}

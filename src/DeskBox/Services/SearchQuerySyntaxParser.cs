using DeskBox.Models;

namespace DeskBox.Services;

internal enum SearchInlineScope
{
    None,
    Apps,
    Files,
    Folders,
    Images,
    Documents,
    Videos,
    Music,
    Archives,
    Todos,
    Notes,
    Clipboard,
    Widgets,
    Settings,
    Commands
}

internal readonly record struct ParsedSearchQuery(
    string RawQuery,
    string EffectiveQuery,
    SearchInlineScope Scope,
    string? ScopeBadgeText,
    string? QuickTodoText,
    string? QuickNoteText,
    bool IsQuickTodoIntent = false,
    bool IsQuickNoteIntent = false,
    bool IsLiteral = false)
{
    public bool HasScopeFilter => Scope != SearchInlineScope.None;
    public bool AllowsEmptyEffectiveQuery =>
        Scope is SearchInlineScope.Clipboard or
                 SearchInlineScope.Todos or
                 SearchInlineScope.Notes or
                 SearchInlineScope.Widgets or
                 SearchInlineScope.Settings or
                 SearchInlineScope.Commands or
                 SearchInlineScope.Apps;
}

/// <summary>
/// Parses lightweight command-palette style prefixes (app:, file:, folder:, img:, doc:,
/// video:, music:, archive:, todo:, note:, clip:, widget:, set:, >) and quick-create commands
/// (todo/待办, note/随记) without colliding with Windows drive paths (e.g. C:\ or D:/).
/// </summary>
internal static class SearchQuerySyntaxParser
{
    private static readonly (string Prefix, SearchInlineScope Scope, string Badge)[] s_colonScopes =
    [
        ("apps", SearchInlineScope.Apps, "app:"),
        ("app", SearchInlineScope.Apps, "app:"),
        ("应用", SearchInlineScope.Apps, "应用:"),
        ("files", SearchInlineScope.Files, "file:"),
        ("file", SearchInlineScope.Files, "file:"),
        ("文件", SearchInlineScope.Files, "文件:"),
        ("folders", SearchInlineScope.Folders, "folder:"),
        ("folder", SearchInlineScope.Folders, "folder:"),
        ("dir", SearchInlineScope.Folders, "dir:"),
        ("文件夹", SearchInlineScope.Folders, "文件夹:"),
        ("目录", SearchInlineScope.Folders, "目录:"),
        ("images", SearchInlineScope.Images, "img:"),
        ("image", SearchInlineScope.Images, "img:"),
        ("img", SearchInlineScope.Images, "img:"),
        ("pic", SearchInlineScope.Images, "pic:"),
        ("图片", SearchInlineScope.Images, "图片:"),
        ("documents", SearchInlineScope.Documents, "doc:"),
        ("document", SearchInlineScope.Documents, "doc:"),
        ("docs", SearchInlineScope.Documents, "doc:"),
        ("doc", SearchInlineScope.Documents, "doc:"),
        ("文档", SearchInlineScope.Documents, "文档:"),
        ("videos", SearchInlineScope.Videos, "video:"),
        ("video", SearchInlineScope.Videos, "video:"),
        ("视频", SearchInlineScope.Videos, "视频:"),
        ("music", SearchInlineScope.Music, "music:"),
        ("audio", SearchInlineScope.Music, "audio:"),
        ("音乐", SearchInlineScope.Music, "音乐:"),
        ("音频", SearchInlineScope.Music, "音频:"),
        ("archives", SearchInlineScope.Archives, "archive:"),
        ("archive", SearchInlineScope.Archives, "archive:"),
        ("zip", SearchInlineScope.Archives, "zip:"),
        ("压缩包", SearchInlineScope.Archives, "压缩包:"),
        ("todos", SearchInlineScope.Todos, "todo:"),
        ("todo", SearchInlineScope.Todos, "todo:"),
        ("待办", SearchInlineScope.Todos, "待办:"),
        ("notes", SearchInlineScope.Notes, "note:"),
        ("note", SearchInlineScope.Notes, "note:"),
        ("随记", SearchInlineScope.Notes, "随记:"),
        ("clipboard", SearchInlineScope.Clipboard, "clip:"),
        ("clip", SearchInlineScope.Clipboard, "clip:"),
        ("cb", SearchInlineScope.Clipboard, "cb:"),
        ("剪贴板", SearchInlineScope.Clipboard, "剪贴板:"),
        ("widgets", SearchInlineScope.Widgets, "widget:"),
        ("widget", SearchInlineScope.Widgets, "widget:"),
        ("小组件", SearchInlineScope.Widgets, "小组件:"),
        ("settings", SearchInlineScope.Settings, "set:"),
        ("setting", SearchInlineScope.Settings, "set:"),
        ("set", SearchInlineScope.Settings, "set:"),
        ("设置", SearchInlineScope.Settings, "设置:"),
        ("cmd", SearchInlineScope.Commands, ">"),
        ("命令", SearchInlineScope.Commands, ">")
    ];

    private static readonly string[] s_quickTodoPrefixes =
        ["todo", "todos", "td", "task", "t", "待办"];

    private static readonly string[] s_quickNotePrefixes =
        ["note", "notes", "jot", "n", "随记", "速记", "记"];

    // The live editor must see the delimiter even when the body is still empty.
    // Colon prefixes stay in search scope. Never trim the end of a pasted draft.
    internal static WidgetKind? SplitQuickCreateInput(string input, out string body, bool preferCalculator = true)
    {
        body = input;
        ReadOnlySpan<char> text = input.AsSpan().TrimStart();
        // Symbols are complete commands on their own. A pasted expression still
        // belongs to the calculator, and the rest of a draft is always literal.
        if (!text.IsEmpty && text[0] is '+' or '＋' or ';' or '；')
        {
            bool todo = text[0] is '+' or '＋';
            if (todo && preferCalculator && text.Length > 1 && SearchCalculatorEvaluator.TryEvaluate(input, out _))
                return null;

            body = text[1..].TrimStart().ToString();
            return todo ? WidgetKind.Todo : WidgetKind.QuickCapture;
        }

        int separator = text.IndexOfAny(' ', '\u3000', '\t');
        if (separator <= 0)
        {
            return null;
        }

        ReadOnlySpan<char> prefix = text[..separator];
        WidgetKind kind;
        if (MatchesPrefix(prefix, s_quickTodoPrefixes))
        {
            kind = WidgetKind.Todo;
        }
        else if (prefix is "~" or "～" || MatchesPrefix(prefix, s_quickNotePrefixes))
        {
            kind = WidgetKind.QuickCapture;
        }
        else
        {
            return null;
        }

        body = text[(separator + 1)..].TrimStart().ToString();
        return kind;

        static bool MatchesPrefix(ReadOnlySpan<char> prefix, string[] aliases)
        {
            foreach (string alias in aliases)
            {
                if (prefix.Equals(alias, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    // Only quotes around a quick-entry prefix escape the command. Preserve
    // Everything's existing quote handling for ordinary phrases and paths.
    internal static bool IsQuotedQuickInput(string input)
    {
        var text = input.AsSpan().Trim();
        if (text.Length < 3 || text[0] != '"' || text[^1] != '"') return false;
        var inner = text[1..^1].TrimStart();
        return !inner.IsEmpty && (inner[0] is '+' or '＋' or ';' or '；' ||
            SplitQuickCreateInput(inner.ToString(), out _).HasValue);
    }

    public static ParsedSearchQuery Parse(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return new ParsedSearchQuery(
                RawQuery: rawQuery ?? string.Empty,
                EffectiveQuery: string.Empty,
                Scope: SearchInlineScope.None,
                ScopeBadgeText: null,
                QuickTodoText: null,
                QuickNoteText: null);
        }

        string trimmed = rawQuery.Trim();
        if (IsQuotedQuickInput(trimmed))
        {
            return new(rawQuery, trimmed[1..^1].Trim(), SearchInlineScope.None,
                null, null, null, IsLiteral: true);
        }
        string? quickTodo = TryParseQuickTodoInternal(trimmed, out bool isTodoIntent);
        bool isNoteIntent = false;
        string? quickNote = isTodoIntent ? null : TryParseQuickNoteInternal(trimmed, out isNoteIntent);
        bool quickNoteIntent = !isTodoIntent && isNoteIntent;

        // '>' prefix enters Command/Settings palette scope (VS Code / PowerToys CmdPal style).
        if (trimmed[0] is '>' or '＞')
        {
            string body = trimmed[1..].Trim();
            return new ParsedSearchQuery(
                RawQuery: rawQuery,
                EffectiveQuery: body,
                Scope: SearchInlineScope.Commands,
                ScopeBadgeText: ">",
                QuickTodoText: quickTodo,
                QuickNoteText: quickNote,
                IsQuickTodoIntent: isTodoIntent,
                IsQuickNoteIntent: quickNoteIntent);
        }

        // Guard Windows drive paths such as "C:\" or "D:/" or bare "C:".
        if (IsWindowsDrivePrefix(trimmed))
        {
            return new ParsedSearchQuery(
                RawQuery: rawQuery,
                EffectiveQuery: trimmed,
                Scope: SearchInlineScope.None,
                ScopeBadgeText: null,
                QuickTodoText: null,
                QuickNoteText: null);
        }

        foreach (var (prefix, scope, badge) in s_colonScopes)
        {
            if (trimmed.Length > prefix.Length &&
                trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                trimmed[prefix.Length] is ':' or '：')
            {
                string body = trimmed[(prefix.Length + 1)..].Trim();
                if (scope == SearchInlineScope.Todos && string.IsNullOrEmpty(quickTodo) && !string.IsNullOrWhiteSpace(body))
                {
                    quickTodo = body;
                }
                else if (scope == SearchInlineScope.Notes && string.IsNullOrEmpty(quickNote) && !string.IsNullOrWhiteSpace(body))
                {
                    quickNote = body;
                }

                return new ParsedSearchQuery(
                    RawQuery: rawQuery,
                    EffectiveQuery: body,
                    Scope: scope,
                    ScopeBadgeText: badge,
                    QuickTodoText: quickTodo,
                    QuickNoteText: quickNote,
                    IsQuickTodoIntent: isTodoIntent || scope == SearchInlineScope.Todos,
                    IsQuickNoteIntent: quickNoteIntent || scope == SearchInlineScope.Notes);
            }
        }

        string effective = !string.IsNullOrEmpty(quickTodo)
            ? quickTodo
            : !string.IsNullOrEmpty(quickNote)
                ? quickNote
                : (isTodoIntent || quickNoteIntent) ? string.Empty : trimmed;

        return new ParsedSearchQuery(
            RawQuery: rawQuery,
            EffectiveQuery: effective,
            Scope: SearchInlineScope.None,
            ScopeBadgeText: null,
            QuickTodoText: quickTodo,
            QuickNoteText: quickNote,
            IsQuickTodoIntent: isTodoIntent,
            IsQuickNoteIntent: quickNoteIntent);
    }

    public static bool TryParseQuickTodoCommand(string? query, out string todoText)
    {
        string? parsed = TryParseQuickTodoInternal(query, out _);
        todoText = parsed ?? string.Empty;
        return !string.IsNullOrEmpty(todoText);
    }

    public static bool TryParseQuickNoteCommand(string? query, out string noteText)
    {
        string? parsed = TryParseQuickNoteInternal(query, out _);
        noteText = parsed ?? string.Empty;
        return !string.IsNullOrEmpty(noteText);
    }

    public static bool LooksLikeFileSystemPath(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = query.AsSpan().Trim();
        if (trimmed.Length >= 2 &&
            trimmed[0] == '"' &&
            trimmed[^1] == '"' &&
            trimmed[1..^1].IndexOf('"') < 0)
        {
            trimmed = trimmed[1..^1].Trim();
        }

        return IsWindowsDrivePrefix(trimmed) ||
               trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
               trimmed.StartsWith(@"~\", StringComparison.Ordinal) ||
               trimmed.StartsWith(@"~/", StringComparison.Ordinal);
    }

    public static bool MatchesScope(SearchResultItem item, SearchInlineScope scope) => scope switch
    {
        SearchInlineScope.None => true,
        SearchInlineScope.Apps => item.IsApplication,
        SearchInlineScope.Files =>
            item.Kind is SearchResultKind.File or SearchResultKind.Folder,
        SearchInlineScope.Folders =>
            item.Kind == SearchResultKind.Folder,
        SearchInlineScope.Images =>
            item.Kind == SearchResultKind.File &&
            FileCategoryHelper.Categorize(item.Title) == FileCategory.Image,
        SearchInlineScope.Documents =>
            item.Kind == SearchResultKind.File &&
            FileCategoryHelper.Categorize(item.Title) == FileCategory.Document,
        SearchInlineScope.Videos =>
            item.Kind == SearchResultKind.File &&
            FileCategoryHelper.Categorize(item.Title) == FileCategory.Video,
        SearchInlineScope.Music =>
            item.Kind == SearchResultKind.File &&
            FileCategoryHelper.Categorize(item.Title) == FileCategory.Music,
        SearchInlineScope.Archives =>
            item.Kind == SearchResultKind.File &&
            FileCategoryHelper.Categorize(item.Title) == FileCategory.Archive,
        SearchInlineScope.Todos =>
            item.Kind == SearchResultKind.Todo ||
            (item.Kind == SearchResultKind.Action &&
             item.ActionId is not null &&
             (item.ActionId == "new-todo" ||
              item.ActionId == "open-todo" ||
              item.ActionId.StartsWith("quick-todo:", StringComparison.Ordinal))),
        SearchInlineScope.Notes =>
            item.Kind == SearchResultKind.QuickCapture ||
            (item.Kind == SearchResultKind.Action &&
             item.ActionId is not null &&
             (item.ActionId == "new-note" ||
              item.ActionId == "quick-jot" ||
              item.ActionId == "open-quickcapture" ||
              item.ActionId.StartsWith("quick-note:", StringComparison.Ordinal))),
        SearchInlineScope.Clipboard =>
            item.Kind == SearchResultKind.Clipboard ||
            (item.Kind == SearchResultKind.Action &&
             item.ActionId is not null &&
             (item.ActionId.StartsWith("clipboard:", StringComparison.Ordinal) ||
              item.ActionId.StartsWith("clipboard-copy:", StringComparison.Ordinal))),
        SearchInlineScope.Widgets =>
            item.Kind == SearchResultKind.CustomWidget,
        SearchInlineScope.Settings =>
            item.Kind == SearchResultKind.Action &&
            item.ActionId is not null &&
            (item.ActionId == "open-settings" ||
             item.ActionId.StartsWith("open-settings:", StringComparison.Ordinal)),
        SearchInlineScope.Commands =>
            item.Kind == SearchResultKind.Action,
        _ => true
    };

    public static bool NeedsFileProvider(SearchInlineScope scope) => scope is
        SearchInlineScope.None or
        SearchInlineScope.Apps or
        SearchInlineScope.Files or
        SearchInlineScope.Folders or
        SearchInlineScope.Images or
        SearchInlineScope.Documents or
        SearchInlineScope.Videos or
        SearchInlineScope.Music or
        SearchInlineScope.Archives;

    public static bool NeedsDeskBoxContentProvider(SearchInlineScope scope) => scope is
        SearchInlineScope.None or
        SearchInlineScope.Todos or
        SearchInlineScope.Notes or
        SearchInlineScope.Clipboard or
        SearchInlineScope.Widgets;

    private static bool IsWindowsDrivePrefix(ReadOnlySpan<char> trimmed) =>
        trimmed.Length >= 2 &&
        char.IsAsciiLetter(trimmed[0]) &&
        trimmed[1] == ':' &&
        (trimmed.Length == 2 || trimmed[2] is '\\' or '/');

    private static string? TryParseQuickTodoInternal(string? query, out bool isIntent)
    {
        isIntent = false;
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        ReadOnlySpan<char> span = query.AsSpan().Trim();
        if (span[0] is '+' or '＋')
        {
            if (span.Length > 1 && SearchCalculatorEvaluator.TryEvaluate(query, out _))
            {
                return null;
            }

            isIntent = true;
            ReadOnlySpan<char> body = span[1..].Trim();
            return body.IsEmpty ? null : body.ToString();
        }

        return TryParseQuickCommand(query, s_quickTodoPrefixes, out isIntent);
    }

    private static string? TryParseQuickNoteInternal(string? query, out bool isIntent)
    {
        isIntent = false;
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        ReadOnlySpan<char> span = query.AsSpan().Trim();
        if (span[0] is ';' or '；' or '~' or '～')
        {
            if (span[0] == '~' && span.Length > 1 && span[1] is '/' or '\\')
            {
                return null;
            }

            isIntent = true;
            ReadOnlySpan<char> body = span[1..].Trim();
            return body.IsEmpty ? null : body.ToString();
        }

        return TryParseQuickCommand(query, s_quickNotePrefixes, out isIntent);
    }

    private static string? TryParseQuickCommand(
        string? query,
        ReadOnlySpan<string> prefixes,
        out bool isIntent)
    {
        isIntent = false;
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        ReadOnlySpan<char> span = query.AsSpan().Trim();
        foreach (string prefix in prefixes)
        {
            if (!span.StartsWith(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                span.Length <= prefix.Length)
            {
                continue;
            }

            char delimiter = span[prefix.Length];
            if (!char.IsWhiteSpace(delimiter) && delimiter is not (':' or '：'))
            {
                continue;
            }

            isIntent = true;
            ReadOnlySpan<char> body = span[(prefix.Length + 1)..].Trim();
            return body.IsEmpty ? null : body.ToString();
        }

        return null;
    }
}

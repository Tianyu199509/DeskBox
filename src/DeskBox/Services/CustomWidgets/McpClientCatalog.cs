namespace DeskBox.Services;

internal enum McpSetupAction { Import, CopyConfig, CopyCommand, Guide }

internal sealed record McpClientOption(string Id, string Name, McpSetupAction Action,
    McpConfigFormat Format = McpConfigFormat.StandardJson, string? Guide = null);

internal static class McpClientCatalog
{
    internal static readonly IReadOnlyList<McpClientOption> Clients =
    [
        new("claude", "Claude Desktop", McpSetupAction.CopyConfig,
            Guide: "https://support.claude.com/en/articles/10949351-getting-started-with-local-mcp-servers-on-claude-desktop"),
        new("chatgpt", "ChatGPT", McpSetupAction.Guide,
            Guide: "https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt"),
        new("workbuddy", "WorkBuddy", McpSetupAction.CopyConfig,
            Guide: "https://www.workbuddy.cn/docs/workbuddy/From-Beginner-to-Expert-Guide/Function-Description/Connector"),
        new("codex", "Codex", McpSetupAction.CopyConfig, McpConfigFormat.CodexToml,
            "https://developers.openai.com/codex/mcp"),
        new("claude-code", "Claude Code", McpSetupAction.CopyCommand, McpConfigFormat.CliRegistration),
        new("cursor", "Cursor", McpSetupAction.Import),
        new("vscode", "VS Code", McpSetupAction.Import, McpConfigFormat.VsCodeJson),
        new("cherry", "Cherry Studio", McpSetupAction.CopyConfig),
        new("cline", "Cline", McpSetupAction.CopyConfig),
        new("opencode", "OpenCode", McpSetupAction.CopyConfig, McpConfigFormat.OpenCodeJson),
        new("gemini", "Gemini CLI", McpSetupAction.CopyCommand, McpConfigFormat.CliRegistration),
        new("dsh", "DeepSeek Harness", McpSetupAction.CopyConfig, McpConfigFormat.DeepSeekHarnessYaml),
        new("other", "", McpSetupAction.CopyConfig)
    ];

    internal static bool Matches(McpClientOption app, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || app.Id == "other") return false;
        static string Normalize(string value) => value.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();
        string client = Normalize(name);
        return Normalize(app.Name) == client || Normalize(app.Id) == client ||
            (app.Id, client) is ("vscode", "visualstudiocode") or ("codex", "codexcli") or
                ("codex", "openaicodex") or ("codex", "codexmcpclient") or ("claude", "claudeai") or ("claude-code", "claudecodecli");
    }

    internal static IReadOnlyList<McpClientOption> Order(string? recent, IReadOnlySet<string> installed) =>
        Clients.OrderByDescending(app => Matches(app, recent)).ThenByDescending(app => installed.Contains(app.Id)).ToArray();

    internal static IReadOnlySet<string> Detect()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (CustomWidgetAgentConnectorService.TryFindCursorExecutable() is not null) found.Add("cursor");
        if (CustomWidgetAgentConnectorService.TryFindVsCodeExecutable() is not null) found.Add("vscode");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (id, path) in new[]
        {
            ("claude","Anthropic/Claude/Claude.exe"), ("workbuddy","Programs/WorkBuddy/WorkBuddy.exe"),
            ("cherry","Programs/Cherry Studio/Cherry Studio.exe"), ("codex","Microsoft/WindowsApps/codex.exe"),
            ("chatgpt","Microsoft/WindowsApps/ChatGPT.exe")
        })
        {
            if (File.Exists(Path.Combine(local, path))) found.Add(id);
        }
        return found;
    }

    internal static string Snippet(McpClientOption client, string? path = null, bool? packaged = null)
    {
        if (client.Action == McpSetupAction.Guide) return string.Empty;
        if (client.Action == McpSetupAction.CopyCommand)
        {
            string executable = CustomWidgetAgentConnectorService.ResolveMcpCommandExecutable(path, packaged);
            return CustomWidgetAgentConnectorService.BuildCliRegistration(client.Id, executable);
        }
        return CustomWidgetAgentConnectorService.BuildMcpSnippet(client.Format, path, packaged);
    }
}

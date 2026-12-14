using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class DeskBoxAgentBridgeServer
{
    // The only long-lived grants belong to one connected pipe, one operation
    // and one configured list instance. No client-supplied "approved" flag.
    internal sealed class TodoSession
    {
        private readonly Dictionary<(WidgetConfig, string), long> _expires = new();
        public bool Allows(WidgetConfig list, string op) =>
            _expires.TryGetValue((list, op), out long until) && Environment.TickCount64 < until;
        public void Allow(WidgetConfig list, string op) =>
            _expires[(list, op)] = Environment.TickCount64 + 15 * 60 * 1000;
    }

    private async Task<string> HandleTodoAsync(string op, JsonElement root, TodoSession? session, CancellationToken token)
    {
        var command = TodoSyncCommand.Parse(op, root);
        var manager = _widgetManagerProvider();
        if (manager is null || _commitApprovalProvider is null)
            return BuildErrorJson("todo.approval_unavailable");
        return await DispatchTodoAsync(command, await manager.GetSyncTodoListsAsync(), _commitApprovalProvider,
            manager.SyncTodoAsync, session, token);
    }

    internal static async Task<string> DispatchTodoAsync(TodoSyncCommand command, WidgetConfig[] lists,
        Func<AgentCommitApprovalRequest, Task<bool>> approve,
        Func<WidgetConfig, TodoSyncCommand, CancellationToken, Task<string>> apply,
        TodoSession? session, CancellationToken token)
    {
        var targets = lists.Where(x => command.WidgetId is null || x.Id == command.WidgetId).ToArray();
        if (targets.Length == 0) return BuildErrorJson("todo.no_enabled_list");
        if (targets.Length > 1)
        {
            if (command.Op != "todo.list") return BuildErrorJson("todo.choose_widget: list first and specify widgetId.");
            if (!await approve(new("todo.list", false, false, false, "DeskBox", command.Op)))
                return BuildErrorJson("todo.denied");
            return BuildSuccessJson(w =>
            {
                w.WriteStartArray("lists");
                foreach (var cfg in targets)
                {
                    w.WriteStartObject();
                    w.WriteString("widgetId", cfg.Id);
                    w.WriteString("name", cfg.Name);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            });
        }

        var list = targets[0];
        if (!command.Session || session?.Allows(list, command.Op) != true)
        {
            bool remember = command.Session && session is not null;
            if (!await approve(new(list.Id, command.Op != "todo.list", false, false, list.Name, command.Op, remember)))
                return BuildErrorJson("todo.denied");
            if (remember) session!.Allow(list, command.Op);
        }
        token.ThrowIfCancellationRequested();
        return await apply(list, command, token);
    }
}

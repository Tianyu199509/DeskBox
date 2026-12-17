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

    internal static async Task<string> DispatchTodoAsync(TodoSyncCommand command, WidgetConfig[] lists,
        Func<AgentCommitApprovalRequest, Task<bool>> approve,
        Func<WidgetConfig, TodoSyncCommand, CancellationToken, Task<string>> apply,
        TodoSession? session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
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
            if (!await approve(new AgentCommitApprovalRequest(list.Id, command.Op is not ("todo.list" or "todo.get"),
                    false, false, list.Name, command.Op, remember)
                { PersonalActions = [PersonalApprovalLine.Create(command.Op, command.Input, list)] }))
                return BuildErrorJson("todo.denied");
            if (remember) session!.Allow(list, command.Op);
        }
        token.ThrowIfCancellationRequested();
        return await apply(list, command, token);
    }
}

using System.Globalization;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services.CustomWidgetCapabilities;
using DeskBox.ViewModels;
using static DeskBox.Services.DeskBoxAgentBridgeServer;

namespace DeskBox.Services;

internal sealed record TodoSyncCommand(
    string Op, string? WidgetId, string? Id, string? ExternalSource, string? ExternalId,
    string? Text, bool? Completed, TodoPriority? Priority, bool ChangeDue, DateTimeOffset? Due,
    bool IncludeDeleted, string? IfUpdatedAt, bool Session, PersonalInput Input)
{
    internal bool Timed => Input.Has("dueAt") && Due.HasValue;
    internal static TodoSyncCommand Parse(string op, JsonElement root)
    {
        var tool = PersonalTools.ByOp(op);
        if (tool is null || !op.StartsWith("todo.", StringComparison.Ordinal)) throw PersonalInput.Invalid("op");
        PersonalTools.Validate(tool, root, pipe: true);
        var input = new PersonalInput(root.Clone());
        input.Identity(op is not ("todo.add" or "todo.list"), op == "todo.list");
        if (op == "todo.update" && !root.EnumerateObject().Any(p => p.Name is not
            ("id" or "externalId" or "externalSource" or "widgetId" or "ifUpdatedAt" or "op" or "session")))
            throw PersonalInput.Invalid("empty patch");
        if (input.Has("dueAt") && input.Has("dueIso")) throw PersonalInput.Invalid("dueAt + dueIso");
        DateTimeOffset? due = null;
        if (input.Read("dueIso") is not (null or "clear"))
            due = new DateTimeOffset(input.Day("dueIso")!.Value.ToDateTime(TimeOnly.MinValue));
        if (input.Read("dueAt") is not (null or "clear")) due = input.Time("dueAt");
        TodoPriority? priority = input.Read("priority") switch
        {
            "high" => TodoPriority.High, "medium" => TodoPriority.Medium, "normal" => TodoPriority.Normal, _ => null
        };
        if (priority is not null && (input.Has("color") || input.Has("important")))
            throw PersonalInput.Invalid("use priority or color/important");
        if (input.Flag("session") == true && root.EnumerateObject().Any(p => p.Name is "addAttachments" or "removeAttachmentIds"))
            throw PersonalInput.Invalid("session");
        return new(op, input.Read("widgetId"), input.Read("id"), input.Read("externalSource", 100), input.Read("externalId"),
            input.Read("text", 2048), input.Flag("completed"), priority, input.Has("dueIso") || input.Has("dueAt"),
            due, input.Flag("includeDeleted") == true, input.Read("ifUpdatedAt"), input.Flag("session") == true, input);
    }

    private bool Matches(TodoItem item) =>
        (Id is null || item.Id == Id) && (ExternalSource is null || item.ExternalSource == ExternalSource) &&
        (ExternalId is null || item.ExternalId == ExternalId);

    internal async Task<string> ApplyAsync(TodoWidgetViewModel vm, CancellationToken token = default, Func<bool>? available = null)
    {
        if (available?.Invoke() == false || vm.IsDisposed || !vm.IsInitialized) return BuildErrorJson("todo.unavailable");
        var matches = vm.SyncItems.Where(Matches);
        if (Op == "todo.list")
        {
            var search = new PersonalSearch(Input);
            var from = Input.Day("dueFrom");
            var to = Input.Day("dueTo");
            var important = Input.Flag("important");
            var overdue = Input.Flag("overdue");
            var now = DateTimeOffset.Now;
            bool Filter(TodoItem row)
            {
                if (!search.Matches(row.CreatedAt, row.UpdatedAt, row.Text)) return false;
                if (row.IsDeleted) return IncludeDeleted && Completed is null && important is null && Priority is null &&
                    overdue is null && from is null && to is null;
                var day = row.DueDate is { } date ? DateOnly.FromDateTime(date.LocalDateTime) : (DateOnly?)null;
                bool late = !row.IsCompleted && (row.HasDueTime ? row.DueDate < now : day < DateOnly.FromDateTime(now.LocalDateTime));
                return (Completed is null || row.IsCompleted == Completed) && (overdue is null || late == overdue) &&
                    (important is null || important == row.IsImportant) && (from is null || day >= from) && (to is null || day <= to) &&
                    (Priority is null || TodoCapabilityMutations.ResolvePriorityString(row) == Input.Read("priority"));
            }
            return BuildSuccessJson(w =>
            {
                w.WriteString("widgetId", vm.WidgetId);
                search.Write(w, matches.Where(Filter), (writer, task) => WriteItem(writer, task, false));
            });
        }

        TodoItem[] found = Id is null && ExternalId is null ? [] : matches.Take(2).ToArray();
        if (found.Length > 1) return BuildErrorJson("todo.ambiguous_key");
        TodoItem? item = found.FirstOrDefault();
        if (item is null && Op != "todo.add") return BuildErrorJson("todo.not_found");
        if (item?.IsDeleted == true && Op != "todo.restore")
            return Op == "todo.remove" ? Result(vm.WidgetId, item, false) : BuildErrorJson("todo.deleted");
        if (IfUpdatedAt is not null && item?.UpdatedAt.ToString("O") != IfUpdatedAt)
            return BuildErrorJson("todo.conflict: re-read updatedAt before retrying.");
        if (Op == "todo.get") return Result(vm.WidgetId, item!, false, detail: true);
        if (vm.SyncReadOnly) return BuildErrorJson("todo.read_only");
        return await vm.ApplyPersonalTaskAsync(this, item, token, available);
    }

    internal void Patch(TodoItem task)
    {
        if (Text is not null) task.Text = Text;
        if (Input.Flag("important") is { } important) task.IsImportant = important;
        if (Input.Read("color") is { } color) task.ColorMarker = TodoItem.NormalizeColorMarker(color);
        if (Input.Read("notes", 32768, multiline: true, empty: true) is { } notes)
            task.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes;
        if (Input.Has("steps"))
        {
            var steps = new List<TodoStep>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in Input.Array("steps", 100))
            {
                var step = PersonalInput.Child(element, "id", "text", "completed");
                string? id = step.Read("id");
                var original = task.Steps.FirstOrDefault(s => s.Id == id);
                if (id is not null && (original is null || !ids.Add(id))) throw PersonalInput.Invalid("step.id");
                if (step.Has("completed") && element.GetProperty("completed").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw PersonalInput.Invalid("step.completed");
                string label = step.Read("text", 2048) ?? throw PersonalInput.Invalid("step.text");
                var prior = task.Steps.ElementAtOrDefault(steps.Count);
                if (id is null && prior?.Text == label && ids.Add(prior.Id)) original = prior;
                steps.Add(new TodoStep
                {
                    Id = original?.Id ?? Guid.NewGuid().ToString("N"), Text = label,
                    IsCompleted = step.Flag("completed") ?? original?.IsCompleted ?? false, SortOrder = steps.Count
                });
            }
            task.Steps = steps;
        }
        bool rescheduled = ChangeDue && (task.DueDate != Due || task.HasDueTime != Timed);
        if (ChangeDue)
        {
            task.DueDate = Due;
            task.HasDueTime = Timed;
            if (Due is null)
            {
                task.Recurrence = null;
                task.RecurrenceSeriesId = null;
            }
            else if (rescheduled && task.Recurrence is not null) task.Recurrence.AnchorDueDate = Due;
        }
        if (Input.Has("recurrence") || Input.Has("intervalDays") || Input.Has("weekdays"))
        {
            string mode = Input.Read("recurrence") ?? task.Recurrence?.Mode ?? "none";
            if (mode != "none" && task.DueDate is null) throw PersonalInput.Invalid("recurrence requires a due date");
            var rule = TodoRecurrenceService.CreateRecurrence(mode, task.DueDate);
            if (rule is not null && mode == task.Recurrence?.Mode) rule = task.Recurrence.Clone();
            if (Input.Number("intervalDays", 1, 365) is int interval)
            {
                if (mode != "daily") throw PersonalInput.Invalid("intervalDays");
                rule!.IntervalDays = interval == 1 ? 0 : interval;
            }
            if (Input.Has("weekdays"))
            {
                if (mode != "weekly") throw PersonalInput.Invalid("weekdays");
                int mask = 0;
                foreach (var value in Input.Array("weekdays", 7))
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int day) ||
                        day is < 0 or > 6 || (mask & 1 << day) != 0) throw PersonalInput.Invalid("weekdays");
                    mask |= 1 << day;
                }
                rule!.WeekdayMask = mask;
            }
            task.Recurrence = rule;
            if (rule is null) task.RecurrenceSeriesId = null;
        }
        if (Input.Number("reminderMinutes", -2, TodoReminderOptions.MaximumLeadMinutes) is int minutes)
        {
            if (minutes >= 0 && task.DueDate is null) throw PersonalInput.Invalid("reminder requires due date");
            int? next = minutes == -2 ? null : minutes;
            rescheduled |= task.ReminderOffsetMinutes != next;
            task.ReminderOffsetMinutes = next;
        }
        if (rescheduled)
        {
            task.ReminderLastNotifiedAt = task.ReminderDismissedForDueDate = null;
            task.SnoozedUntil = task.SnoozeLastNotifiedAt = null;
        }
        if (Input.Read("snoozeUntil") is { } snooze)
        {
            var until = snooze == "clear" ? null : Input.Time("snoozeUntil");
            if (until.HasValue && (task.DueDate is null || (Completed ?? task.IsCompleted) ||
                until <= DateTimeOffset.Now || task.ReminderOffsetMinutes == TodoReminderOptions.ReminderOff))
                throw PersonalInput.Invalid("snoozeUntil");
            if (task.SnoozedUntil != until) task.SnoozeLastNotifiedAt = null;
            task.SnoozedUntil = until;
        }
    }

    internal static string Result(string widgetId, TodoItem item, bool changed, bool detail = false) => BuildSuccessJson(w =>
    {
        w.WriteString("widgetId", widgetId);
        w.WriteBoolean("changed", changed);
        w.WritePropertyName("item");
        WriteItem(w, item, detail);
    });

    private static void WriteItem(Utf8JsonWriter w, TodoItem item, bool detail)
    {
        w.WriteStartObject();
        w.WriteString("id", item.Id);
        w.WriteString("externalSource", item.ExternalSource);
        w.WriteString("externalId", item.ExternalId);
        w.WriteString("updatedAt", item.UpdatedAt.ToString("O"));
        w.WriteBoolean("deleted", item.IsDeleted);
        if (!item.IsDeleted)
        {
            w.WriteString("text", item.Text);
            w.WriteBoolean("completed", item.IsCompleted);
            w.WriteString("priority", TodoCapabilityMutations.ResolvePriorityString(item));
            w.WriteString("dueIso", item.DueDate?.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (item.DueDate.HasValue && item.HasDueTime) w.WriteString("dueAt", item.DueDate.Value);
            w.WriteNumber("position", item.SortOrder);
            w.WriteBoolean("important", item.IsImportant);
            w.WriteString("color", item.ColorMarker);
            w.WriteString("createdAt", item.CreatedAt);
            w.WriteString("recurrence", item.Recurrence?.Mode ?? "none");
            if (detail)
            {
                w.WriteString("notes", item.Notes);
                w.WriteNumber("reminderMinutes", item.ReminderOffsetMinutes ?? -2);
                if (item.SnoozedUntil.HasValue) w.WriteString("snoozeUntil", item.SnoozedUntil.Value);
                if (item.CompletedAt.HasValue) w.WriteString("completedAt", item.CompletedAt.Value);
                if (item.Recurrence?.Mode == "daily") w.WriteNumber("intervalDays", Math.Max(1,item.Recurrence.IntervalDays));
                if (item.Recurrence?.Mode == "weekly")
                {
                    w.WriteStartArray("weekdays");
                    for (int i = 0; i < 7; i++) if ((item.Recurrence.WeekdayMask & 1 << i) != 0) w.WriteNumberValue(i);
                    w.WriteEndArray();
                }
                w.WriteString("nextTaskId", item.GeneratedNextItemId);
                w.WriteStartArray("steps");
                foreach (var step in item.Steps)
                {
                    w.WriteStartObject();
                    w.WriteString("id", step.Id);
                    w.WriteString("text", step.Text);
                    w.WriteBoolean("completed", step.IsCompleted);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("noteIds");
                foreach (string id in item.LinkedNoteIds ?? []) w.WriteStringValue(id);
                w.WriteEndArray();
                PersonalFiles.WriteMetadata(w, item.Attachments);
            }
        }
        w.WriteEndObject();
    }
}

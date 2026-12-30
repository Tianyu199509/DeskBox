using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class TodoAgendaUpgradeTests
{
    [Fact]
    public void ClockLabelsUseActualScheduleAndPriorityProgressIsScoped()
    {
        var agenda = new Agenda(
            TaskRow("a", "10:00 Review", "high"),
            TaskRow("b", "Finished", "high", done: true),
            TaskRow("c", "Draft", "normal", time: "09:30"),
            TaskRow("d", "Take a walk", "normal"));
        var day = agenda.Run("onInit").Computed;
        var rows = day["pendingTasks"];
        Assert.Equal("10:00", rows[0].GetProperty("scheduledTime").GetString());
        Assert.Equal("Review", rows[0].GetProperty("displayTitle").GetString());
        Assert.Equal("09:30", rows[1].GetProperty("scheduledTime").GetString());
        Assert.Equal("", rows[2].GetProperty("scheduledTime").GetString());
        Assert.Equal("1/4", day["progressSummary"].GetString());
        var urgent = agenda.Run("setFilter", ("filter", "p1")).Computed;
        Assert.Equal("1/2", urgent["progressSummary"].GetString());
        Assert.Equal(50, urgent["progressPercent"].GetInt32());
        Assert.Equal("false", urgent["canClearDone"].GetString());
        agenda.Run("clearCompletedTasks");
        Assert.Equal("", agenda.State["confirmKind"]);
        Assert.Empty(agenda.Run("commitConfirmation").DispatchedActions);
    }

    [Fact]
    public void DraftFollowsScheduledDayAndInlineEditPreservesUnsubmittedText()
    {
        var agenda = new Agenda { Preview = true };
        agenda.Run("onInit");
        agenda.State["draftTitle"] = "明天14:00 设计评审 p1 #设计";
        var added = agenda.Run("submitDraft");
        Assert.Empty(added.DispatchedActions);
        Assert.Equal("2026-12-27", agenda.State["selectedDate"]);
        var task = added.Computed["pendingTasks"][0];
        Assert.Equal("14:00", task.GetProperty("scheduledTime").GetString());
        Assert.Equal("设计评审", task.GetProperty("displayTitle").GetString());
        Assert.Equal("设计", task.GetProperty("tagText").GetString());
        Assert.Equal("high", task.GetProperty("priority").GetString());

        agenda.State["draftTitle"] = "Keep this draft";
        agenda.Run("beginEditTask", ("id", task.GetProperty("id").GetString()!));
        agenda.State["editTitle"] = "[产品] 10:30 评审";
        agenda.Run("cycleEditPriority");
        agenda.Run("setEditDate", ("date", "none"));
        var saved = agenda.Run("saveEdit");
        Assert.Empty(saved.DispatchedActions);
        Assert.Equal("Keep this draft", agenda.State["draftTitle"]);
        Assert.Equal("all", agenda.State["filter"]);
        var edited = agenda.Rows.Single(r => r.GetField("title") == "[产品] 10:30 评审");
        Assert.Equal("medium", edited.GetField("priority"));
        Assert.Equal("", edited.GetField("dueIso"));
    }

    [Fact]
    public void RenamingOnlyDoesNotReapplyDueTimeOrColorAndRejectsStaleEdits()
    {
        var agenda = new Agenda(TaskRow("a", "Old", "normal", time: "09:30"));
        agenda.Run("onInit");
        agenda.Run("beginEditTask", ("id", "a"));
        agenda.State["editTitle"] = "New";
        var action = Assert.Single(agenda.Run("saveEdit").DispatchedActions);
        Assert.Equal("todo.update", action.Type);
        Assert.Null(action.DueIso);
        Assert.Null(action.Priority);
        Assert.Equal("finishEdit", Assert.Single(action.Then!).Fn);
        agenda.Rows[0].Fields["title"] = "Edited elsewhere";
        var stale = agenda.Run("saveEdit");
        Assert.Empty(stale.DispatchedActions);
        Assert.Single(stale.UiOps);
        Assert.Equal("New", agenda.State["editTitle"]);
    }

    [Fact]
    public void BulkActionsRequireConfirmationAndDoNotTouchTodaysTimedTasks()
    {
        var agenda = new Agenda(
            TaskRow("a", "Yesterday", "high", date: "2026-12-25", overdue: true),
            TaskRow("b", "Today", "medium", time: "09:30", overdue: true),
            TaskRow("c", "Done", "high", date: "2026-12-25", done: true)) { Preview = true };
        agenda.Run("onInit");
        agenda.Run("setFilter", ("filter", "overdue"));
        agenda.Run("rolloverOverdueTasks");
        Assert.Equal("2026-12-25", agenda.Rows[0].GetField("dueIso"));
        agenda.Run("commitConfirmation");
        Assert.Equal("2026-12-26", agenda.Rows[0].GetField("dueIso"));
        Assert.Equal("12-26 09:30", agenda.Rows[1].GetField("dueText"));
        Assert.Equal("2026-12-25", agenda.Rows[2].GetField("dueIso"));

        agenda.Run("removeTaskItem", ("id", "a"));
        agenda.Rows[0].Fields["title"] = "Changed";
        var stale = agenda.Run("commitConfirmation");
        Assert.Single(stale.UiOps);
        Assert.Equal(3, agenda.Rows.Count);
        agenda.Run("removeTaskItem", ("id", "a"));
        agenda.Run("commitConfirmation");
        Assert.Equal(2, agenda.Rows.Count);
    }

    [Fact]
    public void PausedFocusResumesWithoutRestartAndClearsOnCompletion()
    {
        var agenda = new Agenda(TaskRow("a", "Review", "high")) { Preview = true };
        agenda.Run("onInit");
        agenda.Run("startTaskFocus", ("id", "a"));
        agenda.State["pomo.running"] = "false";
        var resume = agenda.Run("startTaskFocus", ("id", "a"));
        Assert.Equal("pomodoro.toggle", Assert.Single(resume.DispatchedActions).Type);
        var complete = agenda.Run("completeFocusTask");
        Assert.Equal("pomodoro.reset", Assert.Single(complete.DispatchedActions).Type);
        Assert.Equal("", agenda.State["focusTaskId"]);
        Assert.Equal("true", agenda.Rows[0].GetField("done"));
    }

    private static CustomWidgetRecord TaskRow(string id, string title, string priority,
        bool done = false, string date = "2026-12-26", string time = "", bool overdue = false) =>
        new()
        {
            Id = id,
            Fields =
            {
                ["title"] = title,
                ["priority"] = priority,
                ["done"] = done ? "true" : "false",
                ["dueIso"] = date,
                ["dueText"] = $"{date[5..]} {time}".TrimEnd(),
                ["isOverdue"] = overdue ? "true" : "false"
            }
        };

    private sealed class Agenda
    {
        private readonly CustomWidgetTemplateBundle _bundle =
            CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.TodoAgendaTemplateId, "zh-CN");
        private readonly CustomWidgetCompiledScript _script;
        private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();
        public bool Preview { get; init; }
        public Dictionary<string, string> State { get; }
        public List<CustomWidgetRecord> Rows { get; private set; }

        public Agenda(params CustomWidgetRecord[] rows)
        {
            _script = CustomWidgetScriptEngine.Compile(_bundle.LogicJs).Compiled!;
            State = new(CustomWidgetManifestParser.Parse(_bundle.ManifestJson).Manifest!.State);
            Rows = [.. rows];
        }

        public CustomWidgetScriptExecutionResult Run(string fn, params (string Key, string Value)[] args)
        {
            var result = CustomWidgetScriptEngine.Execute(_script, fn, new CustomWidgetScriptExecutionInput
            {
                IsPreview = Preview, TodoHasLiveStore = true,
                ClockOverride = new DateTimeOffset(new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Local)),
                I18n = _bundle.Locales!.Locales["zh-CN"], CultureName = "zh-CN",
                Args = args.ToDictionary(pair => pair.Key, pair => pair.Value),
                Collections = new Dictionary<string, List<CustomWidgetRecord>> { ["tasks"] = Rows },
                State = State, Computed = _computed
            });
            Assert.True(result.IsSuccess && result.Invoked, $"{fn}: {result.ErrorMessage}");
            foreach (var (key, value) in result.StateSet) State[key] = value;
            if (result.DirtyCollections.TryGetValue("tasks", out var tasks)) Rows = tasks;
            _computed = result.Computed;
            return result;
        }
    }
}

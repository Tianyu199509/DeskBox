using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class CustomWidgetPomodoroTemplateV2Tests
{
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Local));
    private static readonly CustomWidgetTemplateBundle Bundle =
        CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.PomodoroTemplateId);
    private static readonly CustomWidgetManifest Manifest =
        CustomWidgetManifestParser.Parse(Bundle.ManifestJson).Manifest!.WithLocales(Bundle.Locales);
    private static readonly Dictionary<string, string> Settings =
        Manifest.Settings.ToDictionary(s => s.Key, s => s.DefaultValue ?? string.Empty);

    private static CustomWidgetScriptExecutionResult Run(
        string handler,
        Dictionary<string, string> state,
        List<CustomWidgetRecord>? todos = null,
        List<CustomWidgetRecord>? sessions = null,
        string? taskId = null)
    {
        var compiled = CustomWidgetScriptEngine.Compile(Bundle.LogicJs!);
        Assert.True(compiled.IsSuccess, compiled.ErrorMessage);
        var result = CustomWidgetScriptEngine.Execute(compiled.Compiled!, handler, new CustomWidgetScriptExecutionInput
        {
            State = state,
            Settings = Settings,
            I18n = Manifest.I18n["zh-CN"],
            ClockOverride = Now,
            CultureName = "zh-CN",
            Args = taskId is null ? null : new Dictionary<string, string> { ["id"] = taskId },
            Collections = new Dictionary<string, List<CustomWidgetRecord>>
            {
                ["todos"] = todos ?? [],
                ["sessions"] = sessions ?? []
            }
        });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        foreach (var pair in result.StateSet) state[pair.Key] = pair.Value;
        return result;
    }

    [Fact]
    public void ElapsedTimeAndEstimate_UseHostClockBetweenScriptCallsAndAfterExtension()
    {
        var state = new Dictionary<string, string> { ["pomo.cycle"] = "4" };
        CustomWidgetPomodoroEngine.ToggleStartPause(state, Settings, Now);
        var projection = Run("onInit", state);
        Assert.Equal("完成后休息 15 分钟", projection.Computed["timerSubtitle"].GetString());

        using var document = JsonDocument.Parse(Bundle.ManifestJson);
        var nodes = document.RootElement.GetProperty("elements");
        string Read(string expression) => CustomWidgetExpressionEvaluator.Interpolate(expression, new()
        {
            Settings = Settings, State = state, Computed = projection.Computed,
            I18n = Manifest.I18n["zh-CN"], ClockOverride = Now.AddMinutes(10), CultureName = "zh-CN"
        });

        string forecast = nodes.GetProperty("txt_focus_plan").GetProperty("text").GetString()!;
        Assert.StartsWith("15:00", Read(Manifest.Capsule!.Title!));
        Assert.Equal("40.0", Read(nodes.GetProperty("phase_time_track").GetProperty("value").GetString()!));
        Assert.Equal("达标还需专注约 140 分钟", Read(forecast));
        var extend = nodes.GetProperty("btn_extend_timer").GetProperty("onClick")[0];
        Assert.Equal("pomodoro.extend", extend.GetProperty("type").GetString());
        int seconds = int.Parse(extend.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        CustomWidgetPomodoroEngine.ExtendSeconds(state, Settings, seconds, Now.AddMinutes(10));
        Assert.StartsWith("20:00", Read(Manifest.Capsule.Title!));
        Assert.Equal("达标还需专注约 145 分钟", Read(forecast));
        Assert.Equal("25", Settings["focusMinutes"]);
    }

    [Fact]
    public void LocalizedStartButton_KeepsTheActionLabelAndFreesIconSpaceForLongTranslations()
    {
        using var doc = JsonDocument.Parse(Bundle.ManifestJson);
        var button = doc.RootElement.GetProperty("elements").GetProperty("btn_toggle_pomodoro");
        foreach (string locale in new[] { "zh-CN", "tr-TR", "bn-BD" })
        {
            var context = new CustomWidgetEvaluationContext { Settings = Settings, CultureName = locale };
            string Label(string property) => CustomWidgetExpressionEvaluator.Interpolate(
                button.GetProperty(property).GetString(), context);
            Assert.Equal(locale == "zh-CN" ? "play" : string.Empty, Label("icon"));
            Assert.Equal(LocalizationService.TranslateForCulture(locale, "CustomWidget.Pomodoro.ActionStartFocus"), Label("text"));
        }
    }

    [Fact]
    public void LinkedTask_SurvivesReorderAndNeverCompletesTheNextRowWhenItsIdDisappears()
    {
        var state = new Dictionary<string, string>();
        var first = new CustomWidgetRecord { Id = "first", Fields = { ["title"] = "设计" } };
        var second = new CustomWidgetRecord { Id = "next", Fields = { ["title"] = "开发" } };
        Run("onInit", state, [first, second]);
        CustomWidgetPomodoroEngine.ToggleStartPause(state, Settings, Now);
        Run("refreshView", state, [second, first]);
        Assert.Equal("first", state["linkedTodoId"]);
        var toggle = Run("completeActiveTask", state, [second, first], taskId: "first");
        var action = Assert.Single(toggle.DispatchedActions);
        Assert.Equal("todo.toggle", action.Type);
        Assert.Equal("first", action.TargetId);
        Assert.Equal("taskCompleted", Assert.Single(action.Then!).Fn);
        Assert.Empty(toggle.UiOps);
        var gone = Run("completeActiveTask", state, [second], taskId: "first");
        Assert.Empty(gone.DispatchedActions);
        Assert.Equal("设计", gone.Computed["activeTaskLabel"].GetString());
        Assert.Equal("false", gone.Computed["hasLinkedTodo"].GetString());
        Assert.Empty(Run("completeActiveTask", state, [second], taskId: "next").DispatchedActions);
    }

    [Fact]
    public void DraftCannotChangeAnActiveTaskAndCompletingItKeepsItsHistoryLabel()
    {
        var state = new Dictionary<string, string> { ["taskDraft"] = "   排版   " };
        Run("commitTask", state);
        CustomWidgetPomodoroEngine.ToggleStartPause(state, Settings, Now);
        state["taskDraft"] = "未提交的标题";
        var projection = Run("onSourceData", state);
        Assert.Equal("排版", projection.Computed["activeTaskLabel"].GetString());
        Run("completeActiveTask", state);
        Assert.Empty(state["currentTask"]);
        var collections = new Dictionary<string, List<CustomWidgetRecord>>();
        Assert.True(CustomWidgetPomodoroEngine.TryAdvanceExpiredPhase(
            state, Settings, collections, Now.AddMinutes(25), out _, "zh-CN"));
        Assert.Equal("排版", Assert.Single(collections["sessions"]).Fields["task"]);
    }

    [Fact]
    public void WeeklyReport_CrossesTheYearAndDoesNotDoubleCountTodayOrRepeatRecentTasks()
    {
        var state = new Dictionary<string, string>
        {
            ["pomo.todayDate"] = "2026-01-02", ["pomo.todayCompleted"] = "2", ["pomo.todayMinutes"] = "50"
        };
        static CustomWidgetRecord Session(string date, string task) =>
            new() { Fields = { ["date"] = date, ["task"] = task, ["duration"] = "25m" } };
        var result = Run("onInit", state, sessions:
        [
            Session("2026-01-02", "plan"), Session("2026-01-02", "plan"),
            Session("2025-12-27", "review"), Session("2025-12-26", "review")
        ]);
        var values = result.Computed;
        Assert.Equal(7, values["weekDays"].GetArrayLength());
        Assert.Equal("2025-12-27", values["weekDays"][0].GetProperty("id").GetString());
        Assert.Equal(75, values["weekMinutes"].GetInt32());
        Assert.Equal(2, values["recentTasks"].GetArrayLength());
        Assert.Equal(6, values["goalSegments"].GetArrayLength());
        Assert.Equal("emerald", values["goalSegments"][1].GetProperty("tone").GetString());
        Assert.Equal("idle", values["goalSegments"][2].GetProperty("tone").GetString());
    }
}

using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class TodoTitleScheduleTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-TitleSchedule-");
    private DateTimeOffset _now = new(new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Local));
    private readonly TodoWidgetStore _store;
    private readonly TodoWidgetViewModel _vm;
    private readonly SettingsService _settings;

    public TodoTitleScheduleTests()
    {
        _store = new TodoWidgetStore(_root.FullName, "detail");
        _settings = new SettingsService(Path.Combine(_root.FullName, "prefs"));
        _vm = new TodoWidgetViewModel(_store, new LocalizationService(_settings),
            new WidgetConfig { Id = "detail", WidgetKind = WidgetKind.Todo }, _settings, clock: () => _now);
    }

    [Fact]
    public async Task DirectNewTitleUsesSamePlanAsQuickCapture()
    {
        await _vm.InitializeAsync();
        var item = _vm.OpenNewDetail();
        const string raw = "明天下午3点提醒我开会，sallo周会";
        item.EditText = raw;
        _vm.UpdateTitleSchedule(_vm.DetailSchedule!, raw);
        Assert.Equal(raw, item.EditText);
        Assert.Empty(_vm.Items);
        Assert.True(_vm.DetailSchedule!.Draft.Current.Timed);
        Assert.Same(item, await _vm.FinalizeDetailAsync(raw, false));
        Assert.Equal("sallo 周会", item.EditText);
        var saved = Assert.Single((await _store.LoadAsync()).Items);
        Assert.Equal(raw, saved.Notes);
        Assert.Equal("sallo 周会", saved.Text);
        Assert.Equal(_now.AddDays(1).AddHours(5), saved.DueDate);
        Assert.Equal(0, saved.ReminderOffsetMinutes);
        Assert.Equal(saved.DueDate, TodoReminderService.FindEarliestNextWakeup("detail", [saved], _now, 5));
    }

    [Fact]
    public async Task PauseInTitleAutosavesButKeepsTheOriginalEditorAndSingleTask()
    {
        await _vm.InitializeAsync();
        var item = _vm.OpenNewDetail();
        var draft = _vm.DetailSchedule!;
        item.EditText = "明天";
        await _vm.SaveNewDetailTitleAsync(item.EditText, false, true);
        Assert.Equal("明天", item.EditText);
        Assert.Same(draft, _vm.DetailSchedule);
        item.EditText += "下午3点提醒我开会";
        await _vm.SaveNewDetailTitleAsync(item.EditText, false, true);
        Assert.Equal("明天下午3点提醒我开会", item.EditText);
        Assert.Equal(item.EditText, item.Text);
        Assert.Empty(item.Notes);
        item.EditText += "，sallo周会";
        await _vm.FinalizeDetailAsync(item.EditText, false);
        Assert.Equal("sallo 周会", item.EditText);
        Assert.Equal("明天下午3点提醒我开会，sallo周会", item.Notes);
        Assert.False(_vm.DetailSchedule!.Creating);
        Assert.Single(_vm.Items);
        Assert.Single((await _store.LoadAsync()).Items);
    }

    [Fact]
    public async Task ExpansionRetainsRelativeAnchorAndIndependentOverrides()
    {
        await _vm.InitializeAsync();
        _vm.InputText = "半小时后提醒我喝水";
        var when = _now.AddMinutes(30);
        _vm.ScheduleDraft.SetReminder(10);
        _vm.ScheduleDraft.SetRecurrence(TodoRecurrenceMode.Daily, interval: 3);
        _vm.RefreshScheduleDraft();
        _now = _now.AddMinutes(8);
        var item = _vm.OpenNewDetailFromDraft();
        Assert.Equal("半小时后提醒我喝水", item.EditText);
        Assert.Empty(_vm.InputText);
        Assert.Equal(when, item.DueDate);
        Assert.Equal(10, item.ReminderOffsetMinutes);
        var saved = await _vm.FinalizeDetailAsync(item.EditText + "和休息");
        Assert.Equal(when, saved!.DueDate);
        Assert.Equal(10, saved.ReminderOffsetMinutes);
        Assert.Equal(3, saved.Recurrence!.IntervalDays);
        Assert.Equal("喝水和休息", saved.Text);
    }

    [Fact]
    public async Task AmbiguitySurvivesExpandAndAutosaveUntilUserChooses()
    {
        await _vm.InitializeAsync();
        _vm.InputText = "明天3点提醒我开会";
        var item = _vm.OpenNewDetailFromDraft();
        Assert.Null(item.DueDate);
        Assert.True(_vm.DetailSchedule!.IsUnresolved);
        Assert.Null(await _vm.SaveNewDetailTitleAsync(item.EditText, false, true));
        Assert.Null(await _vm.FinalizeDetailAsync(item.EditText));
        Assert.Empty(_vm.Items);
        Assert.Same(item, _vm.SelectedDetailItem);
        var draft = _vm.DetailSchedule.Draft;
        draft.SetDue(draft.Current.Alternative, true);
        Assert.NotNull(await _vm.FinalizeDetailAsync(item.EditText));
        Assert.Equal(15, Assert.Single((await _store.LoadAsync()).Items).DueDate!.Value.Hour);
    }

    [Fact]
    public async Task ExplicitDateAndClearWinEvenAfterReparsing()
    {
        await _vm.InitializeAsync();
        var item = _vm.OpenNewDetail();
        const string source = "每周一三五下午3点提醒我开会";
        await _vm.SetDueDateAsync(item.Id, _now.AddHours(8));
        await _vm.SetReminderOffsetAsync(item.Id, 25);
        _vm.UpdateTitleSchedule(_vm.DetailSchedule!, source);
        Assert.Equal(_now.AddHours(8), _vm.DetailSchedule!.Draft.Current.Due);
        Assert.Equal(25, _vm.DetailSchedule.Draft.Current.Offset);
        await _vm.SaveNewDetailTitleAsync(source, false, true);
        await _vm.SetDueDateAsync(item.Id, null);
        var updated = await _vm.FinalizeDetailAsync(source + "！", false);
        Assert.Null(updated!.DueDate);
        Assert.Null(updated.Recurrence);
        Assert.Null(updated.ReminderOffsetMinutes);
        Assert.Equal(source + "！", updated.Text);
        Assert.Empty(updated.Notes);
    }

    [Fact]
    public async Task ExistingTaskOnlyMovesOnApplyAndRetainsReminderNotesAndSeries()
    {
        await _vm.InitializeAsync();
        var item = (await _vm.AddItemAsync("sallo 周会", true, _now.AddDays(1).AddHours(5),
            TodoItem.GreenColorMarker, true, TodoRecurrenceMode.Weekly))!;
        await _vm.SetReminderOffsetAsync(item.Id, 15);
        await _vm.UpdateNotesAsync(item.Id, "manual note");
        var series = item.RecurrenceSeriesId;
        _vm.OpenDetail(item.Id);
        var session = _vm.DetailSchedule!;
        const string raw = "sallo 周会，调整到后天下午4点";
        _vm.UpdateTitleSchedule(session, raw);
        Assert.Equal(_now.AddDays(2).AddHours(6), session.Suggestion!.Due);
        await _vm.UpdateItemTextAsync(item.Id, raw);
        var untouched = Assert.Single((await _store.LoadAsync()).Items);
        Assert.Equal(_now.AddDays(1).AddHours(5), untouched.DueDate);
        Assert.True(await _vm.ApplyTitleSuggestionAsync(session, raw));
        var updated = Assert.Single((await _store.LoadAsync()).Items);
        Assert.Equal("sallo 周会", updated.Text);
        Assert.Equal("manual note", updated.Notes);
        Assert.Equal(_now.AddDays(2).AddHours(6), updated.DueDate);
        Assert.Equal(15, updated.ReminderOffsetMinutes);
        Assert.Equal(series, updated.RecurrenceSeriesId);
        Assert.Equal(TodoRecurrenceMode.Weekly, updated.Recurrence!.Mode);
        Assert.True(updated.IsImportant);
        Assert.Equal(TodoItem.GreenColorMarker, updated.ColorMarker);
        Assert.Null(_vm.DetailSchedule!.Suggestion);
    }

    [Fact]
    public async Task DismissSuppressesSameSuggestionAndStaleTextCannotApply()
    {
        await _vm.InitializeAsync();
        var item = (await _vm.AddItemAsync("计划"))!;
        var session = new TodoTitleSchedule(item, false);
        _vm.UpdateTitleSchedule(session, "明天15:00整理文档");
        Assert.NotNull(session.Suggestion);
        session.Dismiss();
        _vm.UpdateTitleSchedule(session, "明天15:00整理文档和图片");
        Assert.Null(session.Suggestion);
        _vm.UpdateTitleSchedule(session, "明天16:00整理文档");
        Assert.NotNull(session.Suggestion);
        Assert.False(await _vm.ApplyTitleSuggestionAsync(session, "wrong title"));
        Assert.Null(item.DueDate);
        Assert.True(await _vm.ApplyTitleSuggestionAsync(session, "明天16:00整理文档"));
        Assert.Equal("整理文档", item.Text);
        Assert.Equal(16, item.DueDate!.Value.Hour);
    }

    [Fact]
    public async Task NotesStepsUnchangedTimeAndDisabledRecognitionRemainLiteral()
    {
        await _vm.InitializeAsync();
        var item = (await _vm.AddItemAsync("明天提交报告"))!;
        _vm.OpenDetail(item.Id);
        _vm.UpdateTitleSchedule(_vm.DetailSchedule!, "明天提交报告并归档");
        Assert.Null(_vm.DetailSchedule!.Suggestion);
        await _vm.UpdateNotesAsync(item.Id, "明天15:00提醒我开会");
        await _vm.AddStepAsync(item.Id, "每周三下午3点检查");
        Assert.Null(item.DueDate);
        _vm.CloseDetail();
        _settings.Settings.Todo.TodoRecognizeTime = false;
        _vm.OpenNewDetail();
        var literal = await _vm.FinalizeDetailAsync("明天下午3点提醒我开会");
        Assert.Null(literal!.DueDate);
        Assert.Equal("明天下午3点提醒我开会", literal.Text);
    }

    [Fact]
    public async Task ChangingOnlyTimeOrOnlyDayPreservesUnmentionedField()
    {
        await _vm.InitializeAsync();
        var old = _now.Date.AddDays(5).AddHours(16).AddMinutes(45);
        var item = (await _vm.AddItemAsync("review", dueDate: new DateTimeOffset(old)))!;
        _vm.OpenDetail(item.Id);
        var session = _vm.DetailSchedule!;
        _vm.UpdateTitleSchedule(session, "review at 3 pm");
        Assert.Equal(old.Date.AddHours(15), session.Suggestion!.Due!.Value.LocalDateTime);
        _vm.UpdateTitleSchedule(session, "review tomorrow");
        Assert.Equal(_now.Date.AddDays(1) + old.TimeOfDay, session.Suggestion!.Due!.Value.LocalDateTime);
        _vm.UpdateTitleSchedule(session, "review in 30 minutes");
        Assert.Equal(_now.AddMinutes(30), session.Suggestion!.Due);
        Assert.Equal(old, item.DueDate!.Value.LocalDateTime);
    }

    [Fact]
    public async Task TodayTabDoesNotRearmClearedRecognition()
    {
        await _vm.InitializeAsync();
        _vm.SelectedFilter = TodoFilter.Today;
        _vm.InputText = "明天下午三点提醒我开会";
        _vm.ScheduleDraft.SetDue(null, false);
        _vm.RefreshScheduleDraft();
        var item = await _vm.AddInputAsync();
        Assert.NotNull(item);
        Assert.Null(item.DueDate);
        Assert.Null(item.ReminderOffsetMinutes);
    }

    [Fact]
    public async Task DetailNewUsesLocalizedPreferencesWithoutChangingNoteOrSteps()
    {
        await _vm.InitializeAsync();
        _settings.Settings.Todo.TodoEveningMinutes = 1145;
        var item = _vm.OpenNewDetail();
        await _vm.UpdateNotesAsync(item.Id, "manual note");
        await _vm.AddStepAsync(item.Id, "每天早上8点记录");
        await _vm.FinalizeDetailAsync("今晚提醒我发邮件");
        Assert.Equal("manual note", item.Notes);
        Assert.Equal(19, item.DueDate!.Value.Hour);
        Assert.Equal(5, item.DueDate.Value.Minute);
        Assert.Single(item.Steps);
        Assert.Null(item.Recurrence);
    }

    [Fact]
    public async Task AnExplicitScheduleForExistingTitleCanBeRejectedOrConfirmed()
    {
        await _vm.InitializeAsync();
        var item = (await _vm.AddItemAsync("项目报告"))!;
        _vm.OpenDetail(item.Id);
        var session = _vm.DetailSchedule!;
        const string raw = "明天3点提醒我提交项目报告";
        _vm.UpdateTitleSchedule(session, raw);
        Assert.False(await _vm.ApplyTitleSuggestionAsync(session, raw));
        Assert.Null(item.DueDate);
        session.Draft.SetDue(session.Draft.Current.Alternative, true);
        Assert.True(await _vm.ApplyTitleSuggestionAsync(session, raw));
        Assert.Equal(15, item.DueDate!.Value.Hour);
        Assert.Equal(0, item.ReminderOffsetMinutes);
    }

    [Fact]
    public async Task EditingOnlyReminderUsesExistingEventAndNeedsApply()
    {
        await _vm.InitializeAsync();
        var due = _now.AddDays(2);
        var item = (await _vm.AddItemAsync("开会", dueDate: due))!;
        _vm.OpenDetail(item.Id);
        var session = _vm.DetailSchedule!;
        const string raw = "开会，提前20分钟提醒";
        _vm.UpdateTitleSchedule(session, raw);
        Assert.Equal(20, session.Suggestion!.Offset);
        Assert.Null(item.ReminderOffsetMinutes);
        Assert.True(await _vm.ApplyTitleSuggestionAsync(session, raw));
        Assert.Equal(due, item.DueDate);
        Assert.Equal(20, item.ReminderOffsetMinutes);
    }

    [Fact]
    public async Task TurningOffRecognitionDuringDraftDoesNotSaveAStaleDate()
    {
        await _vm.InitializeAsync();
        var item = _vm.OpenNewDetail();
        const string text = "明天下午三点提醒我开会";
        await _vm.SaveNewDetailTitleAsync(text, false, true);
        Assert.NotNull(item.DueDate);
        _settings.Settings.Todo.TodoRecognizeTime = false;
        await _vm.FinalizeDetailAsync(text);
        Assert.Equal(text, item.Text);
        Assert.Null(item.DueDate);
        Assert.Null(item.ReminderOffsetMinutes);
    }

    public void Dispose() => _root.Delete(recursive: true);
}

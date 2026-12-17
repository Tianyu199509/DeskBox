using System.Globalization;
using DeskBox.Controls.Todo;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class TodoNaturalScheduleTests
{
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Local));

    [Theory]
    [InlineData("明天下午3点提醒我开会，sallo周会")]
    [InlineData("明天下午３點提醒我開會")]
    [InlineData("Remind me to call tomorrow at 3 pm")]
    [InlineData("明日午後3時に会議をリマインドして")]
    [InlineData("내일 오후 3시에 회의 알려 줘")]
    [InlineData("Erinnere mich morgen um 15 Uhr an den Termin")]
    [InlineData("Rappelle-moi de téléphoner demain à 15h")]
    [InlineData("Recuérdame llamar mañana a las 3 de la tarde")]
    [InlineData("Lembre-me de ligar amanhã às 15:00")]
    [InlineData("Yarın saat 15:00 toplantıyı hatırlat")]
    [InlineData("Напомни мне завтра в 15:00 позвонить")]
    [InlineData("ذكرني غدًا الساعة ٣ مساءً بالاجتماع")]
    [InlineData("कल दोपहर ३ बजे मीटिंग याद दिलाना")]
    [InlineData("আগামীকাল বিকেল ৩টায় মিটিং মনে করিয়ে দাও")]
    public void LocalizedReminderUsesInputLanguageRatherThanInterfaceLanguage(string text)
    {
        var result = TodoNaturalDateParser.Parse(text, Now);
        Assert.True(result.ShouldLatch);
        Assert.True(result.CanSave);
        Assert.True(result.Timed);
        Assert.Equal(Now.AddDays(1).AddHours(5), result.Due);
        Assert.Equal(0, result.Offset);
    }

    [Theory]
    [InlineData("明天下午三点开会提前45分钟提醒我", 45)]
    [InlineData("明天下午3点开会，提前两小时提醒", 120)]
    [InlineData("明天15点开会，2点提醒", 60)]
    [InlineData("明天下午2点提醒我，3点开会", 60)]
    [InlineData("明天下午3点开会，下午2点提醒我", 60)]
    [InlineData("明天15:00开会，提前20分钟提醒", 20)]
    [InlineData("明天15:00开会，提前半小时提醒", 30)]
    [InlineData("明天下午3点开会，不用提醒", -1)]
    public void EventAndNotificationTimesStaySeparateThroughScheduling(string input, int offset)
    {
        var plan = TodoNaturalDateParser.Parse(input, Now);
        Assert.True(plan.CanSave);
        Assert.Equal("开会", plan.Title);
        Assert.Equal(Now.AddDays(1).AddHours(5), plan.Due);
        Assert.Equal(offset, plan.Offset);
        var item = new TodoItem();
        plan.ApplyTo(item);
        Assert.Equal(input, item.Notes);
        var wake = TodoReminderService.FindEarliestNextWakeup("test", [item], Now, 5);
        Assert.Equal(offset == -1 ? null : plan.Due!.Value.AddMinutes(-offset), wake);
    }

    [Theory]
    [InlineData("半小时后提醒我喝水", 30)]
    [InlineData("一个半小时后提醒我喝水", 90)]
    [InlineData("2小时30分钟后提醒我喝水", 150)]
    [InlineData("15分钟后提醒我喝水", 15)]
    [InlineData("30min后提醒我喝水", 30)]
    [InlineData("remind me in 20 minutes to call", 20)]
    [InlineData("dans 10 minutes rappelle-moi de partir", 10)]
    public void RelativeTimesDoNotDriftWhenEditingOrResuming(string input, int min)
    {
        var draft = new TodoScheduleDraft();
        draft.Update(input, Now);
        var copy = draft.Snapshot();
        draft.SetDue(null, false);
        draft.Update(input + "!", Now.AddMinutes(1));
        Assert.Null(draft.Current.Due);
        Assert.Equal(input + "!", draft.Current.Title);
        copy.Update(input + "!", Now.AddMinutes(5));
        Assert.Equal(Now.AddMinutes(min), copy.Current.Due);
    }

    [Theory]
    [InlineData("https://test.com/2026-12-17/15:00")]
    [InlineData(@"C:\文档\明天15点提醒我开会.docx")]
    [InlineData("明天下午提醒我开会.pdf")]
    [InlineData("发布 v1.2.3")]
    [InlineData("1/2 + 1/3")]
    [InlineData("喝 1/2 杯水")]
    [InlineData("三个点子")]
    public void NonScheduleTextIsPreserved(string text)
    {
        var value = TodoNaturalDateParser.Parse(text, Now);
        Assert.False(value.Visible);
        Assert.False(value.ShouldLatch);
        Assert.Equal(text, value.Title);
    }

    [Theory]
    [InlineData("明年2月28号下午三点提醒我开会")]
    [InlineData("02/28/2027 15:00 remind me to call")]
    [InlineData("28/02/2027 15:00 remind me to call")]
    [InlineData("2027/02/28 15:00 remind me to call")]
    public void UnambiguousYearAndMonth(string input)
    {
        var plan = TodoNaturalDateParser.Parse(input, Now);
        Assert.True(plan.CanSave);
        Assert.Equal(new DateTime(2027, 2, 28, 15, 0, 0), plan.Due!.Value.DateTime);
    }

    [Fact]
    public void AmbiguousDateIsOrderedByRegionAndRequiresAChoice()
    {
        foreach (string region in new[] { "en-US", "en-GB" })
        {
            var plan = TodoNaturalDateParser.Parse("03/04 15:00 call", Now, culture: CultureInfo.GetCultureInfo(region));
            Assert.False(plan.CanSave);
            Assert.Equal(region == "en-US" ? 3 : 4, plan.Due!.Value.Month);
            Assert.Equal(region == "en-US" ? 4 : 3, plan.Alternative!.Value.Month);
        }
    }

    [Theory]
    [InlineData("明天3点提醒我开会", "Choice")]
    [InlineData("晚点提醒我开会", "Vague")]
    [InlineData("明天下午3点到4点开会", "Conflict")]
    [InlineData("明天25:90开会", "Invalid")]
    [InlineData("2027-02-29 提交", "Invalid")]
    public void AmbiguityRequiresOneChoiceAndManualEditsWin(string text, string reason)
    {
        var draft = new TodoScheduleDraft();
        draft.Update(text, Now);
        Assert.Equal(reason, draft.Current.Issue.ToString());
        Assert.False(draft.Current.CanSave);
        draft.SetDue(Now.AddDays(2), true);
        draft.SetReminder(-1);
        draft.SetRecurrence(TodoRecurrenceMode.Daily);
        draft.Update("明天15点提醒我开会", Now);
        Assert.True(draft.Current.CanSave);
        Assert.Equal(Now.AddDays(2), draft.Current.Due);
        Assert.Equal(-1, draft.Current.Offset);
        Assert.Equal(TodoRecurrenceMode.Daily, draft.Current.Mode);
    }

    [Fact]
    public void PreferencesAndPastTimesAreExplicit()
    {
        var prefs = new TodoSettingsSlice { TodoEveningMinutes = 19 * 60 + 15 };
        Assert.Equal(Now.Date.AddHours(19.25), TodoNaturalDateParser.Parse("今晚提醒我读书", Now, prefs).Due!.Value.DateTime);
        Assert.True(TodoNaturalDateParser.Parse("今天早上8点提醒我读书", Now).IsPast(Now, prefs));
        prefs.TodoRecognizeTime = false;
        Assert.False(TodoNaturalDateParser.Parse("今晚提醒我读书", Now, prefs).Visible);
    }

    [Theory]
    [InlineData("每周一三五下午三点提醒我开会", 2, 3)]
    [InlineData("每隔两天下午三点提醒我开会", 2, 2)]
    [InlineData("工作日下午三点提醒我开会", 1, 1)]
    public async Task RecurrenceSurvivesStorageAndConsecutiveCompletions(string text, int next, int following)
    {
        using var files = new Scratch();
        var store = new TodoWidgetStore(files.Path, "natural");
        var item = new TodoItem();
        TodoNaturalDateParser.Parse(text, Now).ApplyTo(item);
        await store.SaveAsync(new TodoWidgetData { Items = [item] });
        var loaded = Assert.Single((await store.LoadAsync()).Items);
        Assert.True(TodoRecurrenceService.TryCreateNextOccurrence(loaded, Now, out var second));
        Assert.Equal(Now.Date.AddDays(next).AddHours(15), second!.DueDate!.Value.LocalDateTime);
        Assert.True(TodoRecurrenceService.TryCreateNextOccurrence(second, second.DueDate.Value, out var third));
        Assert.Equal(Now.Date.AddDays(next + following).AddHours(15), third!.DueDate!.Value.LocalDateTime);
        Assert.Equal(item.RecurrenceSeriesId, third.RecurrenceSeriesId);
        Assert.Equal(0, third.ReminderOffsetMinutes);
    }

    [Fact]
    public async Task NativeComposerAndLiveSearchSaveUseSameReminderButExternalSyncStillUsesAllDay()
    {
        using var files = new Scratch();
        var store = new TodoWidgetStore(files.Path, "natural");
        var model = new TodoWidgetViewModel(store, TestServices.CreateLocalizationService(),
            new WidgetConfig { Id = "natural", WidgetKind = WidgetKind.Todo }, clock: () => Now);
        await model.InitializeAsync();
        const string text = "明天下午3点提醒我开会，sallo周会";
        model.InputText = text;
        Assert.Equal(text, model.InputText);
        var plan = model.ScheduleDraft.Current;
        Assert.NotNull(await model.AddInputAsync());
        Assert.True(await model.AddScheduledItemAsync(plan, "live"));
        Assert.True(await model.AddExternalItemAsync(text, plan.Due, TodoPriority.Normal, "sync"));
        var saved = (await store.LoadAsync()).Items;
        Assert.Equal(3, saved.Count);
        Assert.False(saved.Single(i => i.Id == "sync").HasDueTime);
        foreach (var item in saved.Where(i => i.Id != "sync"))
        {
            Assert.Equal("sallo 周会", item.Text);
            Assert.Equal(text, item.Notes);
            Assert.True(item.HasDueTime);
            Assert.Equal(Now.AddDays(1).AddHours(5), TodoReminderService.FindEarliestNextWakeup("natural", [item], Now, 5));
        }
    }

    [Fact]
    public async Task DesktopWidgetWaitsForEnterAndHonorsManualReminder()
    {
        using var files = new Scratch();
        var settings = new SettingsService(files.Path);
        TodoSchedule? submitted = null;
        using var vm = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings, isTodoEnabled: () => true)
        {
            SaveScheduledTodo = (plan, _) => { submitted = plan; return Task.CompletedTask; }
        };
        vm.QueryText = "明天下午3点提醒我开会，sallo周会";
        Assert.Equal(SearchQuickMode.Todo, vm.ActiveQuickMode);
        Assert.False(vm.ShouldTriggerInstantHandoff());
        Assert.Null(submitted);
        vm.ScheduleDraft.SetReminder(45);
        await vm.SubmitAsync();
        Assert.Equal("sallo 周会", submitted!.Title);
        Assert.Equal(45, submitted.Offset);
        Assert.Equal(SearchQuickMode.None, vm.ActiveQuickMode);
        Assert.Empty(vm.QueryText);
    }

    [Fact]
    public void DismissingOneChipKeepsOtherFieldsAndSurvivesEditingAndResume()
    {
        var draft = new TodoScheduleDraft();
        const string text = "每周一三五下午3点提醒我开会";
        draft.Update(text, Now);
        DateTimeOffset? due = draft.Current.Due;
        Assert.NotNull(due);
        Assert.Equal(42, draft.Current.Mask);
        draft.SetReminder(TodoReminderOptions.ReminderOff);
        var resumed = draft.Snapshot();
        resumed.Update(text + "，sallo周会", Now.AddMinutes(5));
        Assert.Equal(due, resumed.Current.Due);
        Assert.Equal(42, resumed.Current.Mask);
        var item = new TodoItem();
        resumed.Current.ApplyTo(item);
        Assert.Null(TodoReminderService.FindEarliestNextWakeup("test", [item], Now, 5));
        resumed.SetReminder(25);
        resumed.SetRecurrence(TodoRecurrenceMode.None);
        resumed.Update(text + "，研发周会", Now);
        Assert.Null(resumed.Current.Recurrence);
        Assert.Equal(due, resumed.Current.Due);
        Assert.Equal(25, resumed.Current.Offset);
        resumed.Current.ApplyTo(item);
        Assert.Equal(due!.Value.AddMinutes(-25), TodoReminderService.FindEarliestNextWakeup("test", [item], Now, 5));
        Assert.Null(item.RecurrenceSeriesId);
    }

    [Fact]
    public void ClearTimeKeepsSourceAndAllowsReaddingWithoutRearmingOldReminderOrSeries()
    {
        var draft = new TodoScheduleDraft();
        const string source = "每天早上9点提醒我开会";
        draft.Update(source, Now);
        draft.SetDue(null, false);
        draft.Update(source + "，sallo周会", Now.AddMinutes(5));
        Assert.True(draft.CanChooseDate);
        Assert.True(draft.Current.CanSave);
        Assert.Null(draft.Current.Due);
        Assert.Null(draft.Current.Recurrence);
        Assert.Null(draft.Current.Offset);
        Assert.Equal(draft.Current.Source, draft.Current.Title);
        draft.SetDue(Now.AddDays(2), true);
        Assert.False(draft.CanChooseDate);
        Assert.Equal(Now.AddDays(2), draft.Current.Due);
        Assert.Null(draft.Current.Recurrence);
        Assert.Equal(TodoReminderOptions.ReminderOff, draft.Current.Offset);
        draft.SetDue(null, false);
        draft.Update("", Now);
        Assert.False(draft.CanChooseDate);
        draft.Update(source, Now);
        Assert.Equal(0, draft.Current.Offset);
        Assert.Equal(TodoRecurrenceMode.Daily, draft.Current.Mode);
    }

    [Fact]
    public void InlineRecurrenceSwitchesBetweenWeekdaySetAndInterval()
    {
        var draft = new TodoScheduleDraft();
        draft.Update("明天下午3点提醒我开会", Now);
        draft.SetRecurrence(TodoRecurrenceMode.Weekly, mask: 42);
        Assert.Equal(DayOfWeek.Friday, draft.Current.Due!.Value.DayOfWeek);
        Assert.Equal(15, draft.Current.Due.Value.Hour);
        Assert.Equal(42, draft.Current.Recurrence!.WeekdayMask);
        draft.SetRecurrence(TodoRecurrenceMode.Daily, interval: 3);
        draft.Update("明天下午3点提醒我开会，sallo周会", Now);
        Assert.Equal(3, draft.Current.Recurrence!.IntervalDays);
        Assert.Equal(0, draft.Current.Recurrence.WeekdayMask);
        Assert.Equal(0, draft.Current.Offset);
    }

    [Fact]
    public void WeekdaysMoveWeekendStartForwardAndRetainTheAlarm()
    {
        var draft = new TodoScheduleDraft();
        draft.Update("周六下午三点提醒我开会", Now);
        Assert.Equal(DayOfWeek.Saturday, draft.Current.Due!.Value.DayOfWeek);
        draft.SetRecurrence(TodoRecurrenceMode.Weekdays);
        Assert.Equal(DayOfWeek.Monday, draft.Current.Due!.Value.DayOfWeek);
        Assert.Equal(15, draft.Current.Due!.Value.Hour);
        Assert.Equal(0, draft.Current.Offset);
        Assert.Equal(TodoRecurrenceMode.Weekdays, draft.Current.Mode);
    }

    [Theory]
    [InlineData("09:30", 570)]
    [InlineData("915", 555)]
    [InlineData("０９：３５", 575)]
    [InlineData("١٦٣٠", 990)]
    [InlineData("0", 0)]
    [InlineData("23", 1380)]
    [InlineData("24:00", -1)]
    [InlineData("23:60", -1)]
    [InlineData("15:", -1)]
    [InlineData("", -1)]
    public void InlineTimeValidatesBeforeMutatingDraft(string input, int minutes)
    {
        Assert.Equal(minutes >= 0, TodoScheduleInput.TryTime(input, out var time));
        if (minutes >= 0) Assert.Equal(TimeSpan.FromMinutes(minutes), time);
    }

    [Theory]
    [InlineData("０", true)]
    [InlineData("10080", true)]
    [InlineData("10081", false)]
    [InlineData("3.5", false)]
    [InlineData("-1", false)]
    [InlineData("abc", false)]
    public void InlineLeadDoesNotSilentlyClampOrDisable(string input, bool valid) =>
        Assert.Equal(valid, TodoScheduleInput.TryNumber(input, 0, TodoReminderOptions.MaximumLeadMinutes, out _));

    [Fact]
    public void OnlyTomorrowShowsTheScheduledClockWithoutLoadingSettingsPageStrings()
    {
        var plan = TodoNaturalDateParser.Parse("明天", Now);
        Assert.True(plan.Due.HasValue);
        Assert.False(plan.Timed);
        var prefs = new TodoSettingsSlice();
        Assert.False(LocalizationService.IsPureSettingsUiKey("Todo.Reminder.AtClock"));
        Assert.Equal("09:00 提醒", TodoSchedulePresenter.ReminderLabel(plan, prefs, "zh-CN"));
        prefs.TodoAllDayReminderTimeMinutes = 585;
        Assert.Equal("09:45 提醒", TodoSchedulePresenter.ReminderLabel(plan, prefs, "zh-CN"));
        Assert.Equal("09:15 提醒", TodoSchedulePresenter.ReminderLabel(plan with { Offset = 30 }, prefs, "zh-CN"));
        var previousDay = TodoSchedulePresenter.ReminderLabel(plan with { Offset = 1440 }, prefs, "zh-CN");
        Assert.Contains("09:45", previousDay);
        Assert.NotEqual("09:45 提醒", previousDay);
        prefs.TodoAllDayReminderEnabled = false;
        Assert.Equal("提醒已关闭", TodoSchedulePresenter.ReminderLabel(plan, prefs, "zh-CN"));
        Assert.Equal("不提醒", TodoSchedulePresenter.ReminderLabel(plan with { Offset = -1 }, prefs, "zh-CN"));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    [InlineData("ja-JP")]
    [InlineData("ko-KR")]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    [InlineData("es-ES")]
    [InlineData("pt-BR")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    [InlineData("tr-TR")]
    [InlineData("hi-IN")]
    [InlineData("bn-BD")]
    public void AllDayChipIsLocalizedInEveryLanguage(string culture)
    {
        var plan = TodoNaturalDateParser.Parse("明天", Now);
        string label = TodoSchedulePresenter.ReminderLabel(plan, new TodoSettingsSlice(), culture);
        Assert.DoesNotContain("Settings.", label);
        Assert.DoesNotContain("Todo.", label);
        Assert.DoesNotContain("{0}", label);
        Assert.Contains("9", label);
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-NaturalSchedule-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}

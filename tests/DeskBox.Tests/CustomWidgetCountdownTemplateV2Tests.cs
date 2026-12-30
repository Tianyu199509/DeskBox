using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class CustomWidgetCountdownTemplateV2Tests
{
    private static readonly CustomWidgetTemplateBundle Bundle =
        CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.CountdownTemplateId);
    private static readonly CustomWidgetManifest Manifest =
        CustomWidgetManifestParser.Parse(Bundle.ManifestJson).Manifest!.WithLocales(Bundle.Locales);
    private readonly Dictionary<string, string> _state = new(Manifest.State);
    private readonly Dictionary<string, string> _settings =
        Manifest.Settings.ToDictionary(x => x.Key, x => x.DefaultValue ?? string.Empty);
    private readonly List<CustomWidgetRecord> _events = [];

    private static DateTimeOffset Local(int y, int m, int d) =>
        new(new DateTime(y, m, d, 12, 0, 0, DateTimeKind.Local));

    private CustomWidgetEvaluationContext Context(CustomWidgetRecord? item = null) => new()
    {
        Settings = _settings, State = _state, ClockOverride = Local(2026, 12, 26),
        CultureName = "zh-CN", I18n = Manifest.I18n["zh-CN"], CurrentItem = item,
        Collections = new Dictionary<string, List<CustomWidgetRecord>> { ["events"] = _events }
    };

    private static JsonElement Node(string id)
    {
        using var document = JsonDocument.Parse(Bundle.ManifestJson);
        return document.RootElement.GetProperty("elements").GetProperty(id).Clone();
    }

    private string Status() => CustomWidgetExpressionEvaluator.Interpolate(
        Node("draft_status_text").GetProperty("text").GetString(), Context());

    private bool CanSave()
    {
        var save = Node("btn_save_event");
        string? enabled = save.GetProperty("enabledWhen").GetString();
        var action = save.GetProperty("onClick")[0];
        Assert.Equal("countdown.upsert", action.GetProperty("type").GetString());
        Assert.Equal("strict", action.GetProperty("mode").GetString());
        Assert.Equal(CustomWidgetExpressionEvaluator.EvaluateCondition(enabled!, Context()),
            CustomWidgetExpressionEvaluator.EvaluateCondition(action.GetProperty("guard").GetString()!, Context()));
        Assert.Contains(action.GetProperty("then").EnumerateArray(), step => step.GetProperty("type").GetString() == "popover.close");
        return CustomWidgetExpressionEvaluator.EvaluateCondition(enabled!, Context());
    }

    [Fact]
    public void ExactDateValidation_RejectsSilentClampingWithoutChangingLegacyRecurrences()
    {
        Assert.False(CustomWidgetCountdownEngine.TryResolveExactEventDate("1901-12-31", "solar", false, out _));
        Assert.False(CustomWidgetCountdownEngine.TryResolveExactEventDate("2100-01-01", "solar", false, out _));
        Assert.False(CustomWidgetCountdownEngine.TryResolveExactEventDate("2026-02-29", "solar", false, out _));
        Assert.True(CustomWidgetCountdownEngine.TryResolveExactEventDate("2024-02-29", "solar", false, out _));
        Assert.True(CustomWidgetCountdownEngine.TryResolveExactEventDate("2025-06-01", "lunar", true, out DateOnly leapDate));
        Assert.True(CustomWidgetCountdownEngine.TrySolarToLunar(leapDate, out int year, out int month, out int day, out bool leap));
        Assert.Equal((2025, 6, 1, true), (year, month, day, leap));
        Assert.False(CustomWidgetCountdownEngine.TryResolveExactEventDate("2025-05-01", "lunar", true, out _));
        var smallMonth = Enumerable.Range(1, 12).First(m =>
            !CustomWidgetCountdownEngine.TryResolveExactEventDate($"2026-{m:D2}-30", "lunar", false, out _));
        Assert.True(CustomWidgetCountdownEngine.TryLunarToSolar(2026, smallMonth, 30, false, out var rolled));
        Assert.True(CustomWidgetCountdownEngine.TrySolarToLunar(rolled, out _, out _, out int clamped, out _));
        Assert.Equal(29, clamped);
    }

    [Fact]
    public void DraftValidation_DisablesSaveForWhitespaceInvalidLeapAndCapacityWithoutBlockingEdits()
    {
        _state["draftTitle"] = "  ";
        _state["draftDate"] = "2026-12-26";
        Assert.False(CanSave());
        Assert.Equal(Manifest.I18n["zh-CN"]["emptyTitleError"], Status());
        _state["draftTitle"] = "生日";
        _state["draftCalendar"] = "lunar";
        _state["draftLunarYear"] = "2025";
        _state["draftLunarMonth"] = "05";
        _state["draftLunarDay"] = "01";
        _state["draftLunarLeap"] = "true";
        Assert.False(CanSave());
        Assert.Equal(Manifest.I18n["zh-CN"]["invalidLunarError"], Status());
        _state["draftLunarMonth"] = "06";
        Assert.True(CanSave());
        Assert.Equal("2025-06-01", CustomWidgetExpressionEvaluator.Interpolate("${$countdown.draft.rawDate}", Context()));
        _events.AddRange(Enumerable.Range(0, 200).Select(_ => new CustomWidgetRecord()));
        Assert.False(CanSave());
        Assert.Equal(Manifest.I18n["zh-CN"]["fullCalendarError"], Status());
        _state["editingEventId"] = _events[0].Id;
        Assert.True(CanSave());
    }

    [Fact]
    public void CalendarSwitch_RoundTripsNewYearAndExposesTheActualNextDate()
    {
        _state["draftDate"] = "2027-02-06";
        foreach (var part in new[] { "Year", "Month", "Day" })
        {
            _state["draftLunar" + part] =
                CustomWidgetExpressionEvaluator.Interpolate("${$countdown.draft.lunar" + part + "}", Context());
        }
        Assert.Equal("2027", _state["draftLunarYear"]);
        Assert.Equal("01", _state["draftLunarMonth"]);
        Assert.Equal("01", _state["draftLunarDay"]);
        _state["draftCalendar"] = "lunar";
        _state["draftRepeat"] = "yearly";
        Assert.Equal("2027-02-06", CustomWidgetExpressionEvaluator.Interpolate("${$countdown.draft.nextDate}", Context()));
        Assert.Equal("2027-02-06", CustomWidgetExpressionEvaluator.Interpolate("${$countdown.draft.lunarSolarDate}", Context()));
    }

    [Fact]
    public void MonthlyPayday_RetainsThePriorMonthsShiftAndSkipsAnAlreadyPaidNextMonth()
    {
        static DateOnly Due(string date, string rule, DateTimeOffset now)
        {
            var collections = new Dictionary<string, List<CustomWidgetRecord>>();
            CustomWidgetCountdownEngine.UpsertEvent(collections, null, "Pay", "💰", date, "solar",
                "monthly", true, false, now, weekendRule: rule);
            return CustomWidgetCountdownEngine.ComputeSnapshot(new Dictionary<string, string>(),
                new Dictionary<string, string>(), collections, now).HeroEvent!.ResolvedTargetDate;
        }

        Assert.Equal(new DateOnly(2024, 1, 1), Due("2023-12-31", "monday", Local(2024, 1, 1)));
        Assert.Equal(new DateOnly(2024, 1, 31), Due("2023-12-31", "monday", Local(2024, 1, 2)));
        Assert.Equal(new DateOnly(2026, 2, 27), Due("2026-01-01", "friday", Local(2026, 1, 31)));
    }

    [Fact]
    public void EventFilter_MatchesCategoryAndUrgency_AndBothDeleteEntrypointsRequireConfirmation()
    {
        var item = new CustomWidgetRecord
        {
            Id = "trip",
            Fields = { ["title"] = "Flight", ["category"] = "Family", ["days"] = "6", ["isCountUp"] = "false" }
        };
        string filter = Node("secondary_events_list").GetProperty("filter").GetString()!;
        _state["eventQuery"] = "  FAMILY ";
        Assert.True(CustomWidgetExpressionEvaluator.EvaluateCondition(filter, Context(item)));
        _state["eventFilter"] = "soon";
        Assert.True(CustomWidgetExpressionEvaluator.EvaluateCondition(filter, Context(item)));
        _settings["urgentDays"] = "3";
        Assert.False(CustomWidgetExpressionEvaluator.EvaluateCondition(filter, Context(item)));
        foreach (string id in new[] { "btn_delete_event", "btn_delete_editing_event" })
        {
            var firstClick = Node(id).GetProperty("onClick");
            Assert.DoesNotContain(firstClick.EnumerateArray(), a => a.GetProperty("type").GetString() == "countdown.delete");
            Assert.Contains(firstClick.EnumerateArray(), a => a.GetProperty("key").GetString() == "confirmDelete" &&
                a.GetProperty("value").GetBoolean());
        }
        var delete = Node("btn_confirm_delete").GetProperty("onClick")[0];
        _state["editingEventId"] = "trip";
        Assert.False(CustomWidgetExpressionEvaluator.EvaluateCondition(delete.GetProperty("guard").GetString()!, Context()));
        _state["confirmDelete"] = "true";
        Assert.True(CustomWidgetExpressionEvaluator.EvaluateCondition(delete.GetProperty("guard").GetString()!, Context()));
    }

    [Fact]
    public async Task NativeActions_PreserveTheDraftOnErrorAndRequireConfirmationAfterEditing()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("DeskBox-countdown-v2-");
        try
        {
            const string id = "countdown-test";
            var store = new CustomWidgetDataStore(id, Path.Combine(directory.FullName, "widgets"));
            await store.WriteWorkspaceBundleAsync(Bundle.ManifestJson, Bundle.LogicJs, locales: Bundle.Locales);
            var settings = new SettingsService(Path.Combine(directory.FullName, "settings.json"));
            using var vm = new CustomWidgetViewModel(
                new WidgetConfig { Id = id, Name = "Dates", WidgetKind = WidgetKind.Custom },
                new LocalizationService(settings), store: store, dispatcherQueue: null, settingsService: settings);
            await vm.InitializeAsync();
            Task Click(string element) => vm.ExecuteActionsAsync(CustomWidgetManifestParser.ParseDispatchedActions(
                Node(element).GetProperty("onClick").GetRawText()));
            Task Set(string key, string value) => vm.ExecuteActionsAsync([new("state.set", Key: key, Value: value)]);
            async Task SwitchCalendar(string value)
            {
                await Set("draftCalendar", value);
                await vm.ExecuteActionsAsync(CustomWidgetManifestParser.ParseDispatchedActions(
                    Node("seg_calendar_type").GetProperty("onChange").GetRawText()),
                    vm.CreateEvaluationContext().WithEventValue(value));
            }

            int count = vm.Collections["events"].Count;
            await Click("btn_new_list_event");
            await Click("preset_birthday");
            Assert.Equal("yearly", vm.State["draftRepeat"]);
            await Set("draftDate", "2027-02-06");
            await SwitchCalendar("lunar");
            Assert.Equal("2027", vm.State["draftLunarYear"]);
            Assert.Equal("01", vm.State["draftLunarMonth"]);
            Assert.Equal("01", vm.State["draftLunarDay"]);
            await Set("draftLunarLeap", "true");
            await Click("btn_save_event");
            Assert.Equal(count, vm.Collections["events"].Count);
            await Set("draftLunarLeap", "false");
            await SwitchCalendar("solar");
            Assert.Equal("2027-02-06", vm.State["draftDate"]);
            await Set("draftTitle", "My date");
            await Set("draftCategory", "Family");
            await Set("draftPinned", "true");
            await Set("draftDate", "2026-02-29");
            await Click("btn_save_event");
            Assert.Equal("My date", vm.State["draftTitle"]);
            Assert.Equal(count, vm.Collections["events"].Count);

            await Set("draftDate", "2024-02-29");
            await Click("btn_save_event");
            var item = Assert.Single(vm.Collections["events"], x => x.GetField("title") == "My date");
            Assert.Equal("Family", item.GetField("category"));
            Assert.Equal("birthday", item.GetField("kind"));
            Assert.Equal("1", item.GetField("pinned"));
            await Click("btn_edit_hero");
            Assert.Equal(item.Id, vm.State["editingEventId"]);
            Assert.Equal("Family", vm.State["draftCategory"]);
            Assert.Equal("🎂", vm.State["draftEmoji"]);
            await Click("btn_delete_editing_event");
            await Click("btn_save_event"); // Sticky footer is Cancel in confirmation mode.
            await Click("btn_confirm_delete");
            Assert.Equal(count + 1, vm.Collections["events"].Count);
            await Click("btn_delete_editing_event");
            await Click("btn_confirm_delete");
            Assert.Equal(count, vm.Collections["events"].Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

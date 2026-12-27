using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class HydrationUpgradeTests
{
    [Fact]
    public void ConfiguredCupsKeepFullHistoryAndOneStepUndoRestoresTheSameRecord()
    {
        var water = new Tracker();
        water.Settings["cupTeaMl"] = "425";
        water.Settings["soundCue"] = "false";
        water.Run("onInit");
        water.Run("logPresetVessel", ("vessel", "smallWater"));
        water.Run("logPresetVessel", ("vessel", "largeBottle"));
        var last = water.Run("logPresetVessel", ("vessel", "teaCup"));
        Assert.Empty(last.DispatchedActions);
        Assert.Equal("1025", water.State["todayMl"]);
        Assert.Equal(2, last.Computed["todayLogs"].GetArrayLength());
        Assert.Equal(3, last.Computed["historyLogs"].GetArrayLength());
        var originalId = water.Logs[0].Id;
        Assert.Equal("425", water.Logs[0].GetField("amountMl"));
        Assert.Equal("12:00", water.Logs[0].GetField("loggedTime"));
        water.Run("undoLastToday");
        Assert.Equal("600", water.State["todayMl"]);
        water.Run("restoreDrink");
        water.Run("restoreDrink");
        Assert.Equal(originalId, water.Logs[0].Id);
        Assert.Equal("1025", water.State["todayMl"]);
        Assert.Equal(3, water.Logs.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(20)]
    public void UndoAfterAddingInPreviewPreservesEveryDemoEntry(int hour)
    {
        var water = new Tracker { Preview = true };
        water.Clock = water.Clock.AddHours(hour - water.Clock.Hour);
        water.Run("onInit");
        var original = water.Logs.Select(row => row.Id).ToArray();
        Assert.Equal("1250", water.State["todayMl"]);
        water.Run("logPresetVessel", ("vessel", "smallWater"));
        var added = water.Logs[0].Id;
        Assert.Equal("1500", water.State["todayMl"]);

        water.Run("undoLastToday");
        Assert.Equal("1250", water.State["todayMl"]);
        Assert.Equal(original, water.Logs.Select(row => row.Id));
        water.Run("undoLastToday");
        Assert.Equal(added, water.Logs[0].Id);
        Assert.Equal("1500", water.State["todayMl"]);
    }

    [Fact]
    public void UndoUsesEntryOrderEvenWhenBackfilledTimePrecedesAnotherDrinkAndYesterdayWasAddedLast()
    {
        var water = new Tracker();
        water.Run("onInit");
        water.Run("logPresetVessel", ("vessel", "smallWater"));
        var noon = Assert.Single(water.Logs).Id;
        water.Run("prepareCustom", ("scope", "today"));
        water.State["customTime"] = "08:00";
        water.State["customMl"] = "425";
        var backfill = water.Run("logCustomCup");
        var morning = water.Logs[0].Id;
        Assert.Equal(noon, backfill.Computed["todayLogs"][0].GetProperty("id").GetString());
        water.Run("shiftHistoryDay", ("by", "-1"));
        water.Run("prepareCustom", ("scope", "history"));
        water.State["customMl"] = "325";
        water.Run("logCustomCup");
        var yesterday = water.Logs[0].Id;
        Assert.Equal("675", water.State["todayMl"]);

        water.Run("undoLastToday");
        Assert.Equal("250", water.State["todayMl"]);
        Assert.Equal(new[] { yesterday, noon }, water.Logs.Select(row => row.Id));
        water.Run("restoreDrink");
        Assert.Equal(morning, water.Logs[0].Id);
        Assert.Equal("675", water.State["todayMl"]);
    }

    [Fact]
    public void HistoryBackfillAndEditingPreserveTodaysGoalAndDisallowFutureEntries()
    {
        var water = new Tracker();
        water.Run("onInit");
        water.Run("showTodayLogs");
        water.Run("shiftHistoryDay", ("by", "-1"));
        water.Run("prepareCustom", ("scope", "history"));
        Assert.Equal("2026-12-25", water.State["entryDay"]);
        water.State["customTime"] = "09:45";
        water.State["customMl"] = "325";
        water.State["customNote"] = "Tea";
        water.State["drinkKind"] = "tea";
        water.Run("logCustomCup");
        var original = Assert.Single(water.Logs);
        Assert.Equal("2026-12-25", original.GetField("day"));
        Assert.Equal("0", water.State["todayMl"]);
        water.Run("editDrink", ("id", original.Id));
        water.State["customMl"] = "400";
        var result = water.Run("logCustomCup");
        Assert.Equal(original.Id, Assert.Single(water.Logs).Id);
        Assert.Equal("400", water.Logs[0].GetField("amountMl"));
        Assert.Equal("09:45", water.Logs[0].GetField("loggedTime"));
        Assert.Equal(20, result.Computed["historyPercent"].GetInt32());
        Assert.Equal("0", water.State["todayMl"]);
        water.Run("prepareCustom", ("scope", "today"));
        water.State["customTime"] = "14:00";
        var rejected = water.Run("logCustomCup");
        Assert.Single(rejected.UiOps);
        Assert.Empty(rejected.DispatchedActions);
        Assert.Single(water.Logs);
    }

    [Fact]
    public void SnoozeAndQuietHoursSuppressNotificationsAndRolloverKeepsHistory()
    {
        var water = new Tracker();
        water.Run("onInit");
        water.Run("logPresetVessel");
        water.Clock = water.Clock.AddMinutes(60);
        Assert.Equal("notify", Assert.Single(water.Run("onTick").UiOps).Type);
        Assert.Empty(water.Run("onTick").UiOps);
        water.Run("snoozeReminder");
        water.Clock = water.Clock.AddMinutes(14);
        Assert.Empty(water.Run("onTick").UiOps);
        water.Clock = water.Clock.AddMinutes(1);
        Assert.Equal("notify", Assert.Single(water.Run("onTick").UiOps).Type);
        water.Clock = water.Clock.AddHours(10);
        Assert.Empty(water.Run("onTick").UiOps);
        water.Clock = water.Clock.AddHours(1);
        water.Run("onTick");
        Assert.Equal("0", water.State["todayMl"]);
        Assert.Equal("2026-12-27", water.State["historyDate"]);
        Assert.Single(water.Logs);
    }

    [Fact]
    public void SevenDayComparisonUsesDisjointPeriodsAndPreviousDayRecordsNeverCountAsToday()
    {
        var water = new Tracker();
        for (var i = 0; i < 14; i++)
        {
            water.Logs.Add(new CustomWidgetRecord
            {
                Id = $"cup-{i}",
                Fields =
                {
                    ["day"] = water.Clock.AddDays(-i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    ["amountMl"] = i < 7 ? "2100" : "1750",
                    ["loggedTime"] = "10:00",
                    ["kind"] = "water"
                }
            });
        }
        var state = water.Run("onInit").Computed;
        Assert.Equal("2100", state["todayMlDisplay"].GetString());
        Assert.Equal("100%", state["percentText"].GetString());
        Assert.Equal("7/28", state["heatGoalFraction"].GetString());
        Assert.Equal("+350 ml", state["changeLabel"].GetString());
        Assert.Equal(7, state["trend7Days"].GetArrayLength());
        Assert.Equal(1750, state["trend7Days"][0].GetProperty("previous").GetInt32());
        water.Clock = water.Clock.AddHours(3);
        Assert.Empty(water.Run("onTick").UiOps);
    }

    [Fact]
    public void DeletionIsReversibleOnlyForTheCurrentOperationAndPreviewNeverNotifies()
    {
        var water = new Tracker { Preview = true };
        water.Run("onInit");
        water.Run("deleteLog", ("id", water.Logs[0].Id));
        Assert.Equal("950", water.State["todayMl"]);
        water.Clock = water.Clock.AddMinutes(6);
        water.Run("undoLastToday");
        Assert.Equal("950", water.State["todayMl"]);
        water.Clock = water.Clock.AddHours(1);
        Assert.Empty(water.Run("onTick").UiOps);
    }

    [Fact]
    public void RoundedPercentNeverAnnouncesCompletionBeforeTheGoal()
    {
        var water = new Tracker();
        water.Settings["dailyGoalMl"] = "6000";
        water.Logs.Add(new CustomWidgetRecord
        {
            Id = "past-drinks",
            Fields = { ["day"] = "2026-12-26", ["amountMl"] = "5975", ["loggedTime"] = "10:30" }
        });
        var state = water.Run("onInit").Computed;
        Assert.Equal("99%", state["percentText"].GetString());
        Assert.Equal(99, state["historyPercent"].GetInt32());
    }

    private sealed class Tracker
    {
        private readonly CustomWidgetTemplateBundle _bundle =
            CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.HydrationStarterId, "zh-CN");
        private readonly CustomWidgetCompiledScript _script;
        private readonly Dictionary<string, JsonElement> _typed;
        private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();
        public Dictionary<string, string> State { get; }
        public Dictionary<string, string> Settings { get; } = new();
        public List<CustomWidgetRecord> Logs { get; private set; } = [];
        public DateTimeOffset Clock { get; set; } = new(new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Local));
        public bool Preview { get; init; }

        public Tracker()
        {
            _script = CustomWidgetScriptEngine.Compile(_bundle.LogicJs).Compiled!;
            var manifest = CustomWidgetManifestParser.Parse(_bundle.ManifestJson).Manifest!;
            State = new(manifest.State);
            _typed = new(manifest.StateJson);
            foreach (var setting in manifest.Settings) Settings[setting.Key] = setting.DefaultValue ?? "";
        }

        public CustomWidgetScriptExecutionResult Run(string fn, params (string Key, string Value)[] args)
        {
            var result = CustomWidgetScriptEngine.Execute(_script, fn, new CustomWidgetScriptExecutionInput
            {
                IsPreview = Preview, ClockOverride = Clock,
                I18n = _bundle.Locales!.Locales["zh-CN"], CultureName = "zh-CN",
                Args = args.ToDictionary(pair => pair.Key, pair => pair.Value),
                Collections = new Dictionary<string, List<CustomWidgetRecord>> { ["logs"] = Logs },
                State = State, StateJson = _typed, Computed = _computed, Settings = Settings
            });
            Assert.True(result.IsSuccess && result.Invoked, $"{fn}: {result.ErrorMessage}");
            foreach (var (key, value) in result.StateSet) State[key] = value;
            foreach (var (key, value) in result.StateSetJson) _typed[key] = value;
            if (result.DirtyCollections.TryGetValue("logs", out var logs)) Logs = logs;
            _computed = result.Computed;
            return result;
        }
    }
}

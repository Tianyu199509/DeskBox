using System.Globalization;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class CustomWidgetWorldClockTemplateV2Tests
{
    private static readonly CustomWidgetTemplateBundle Bundle =
        CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.WorldClockTemplateId);
    private static readonly CustomWidgetManifest Manifest =
        CustomWidgetManifestParser.Parse(Bundle.ManifestJson).Manifest!.WithLocales(Bundle.Locales);
    private readonly Dictionary<string, string> _state = new(Manifest.State);
    private readonly Dictionary<string, string> _settings = new()
    {
        ["city1"] = "America/New_York",
        ["city2"] = "Asia/Kolkata",
        ["city3"] = "Europe/London",
        ["city4"] = "none",
        ["workWindow"] = "09-18",
        ["hourFormat"] = "24h"
    };
    private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();

    private CustomWidgetScriptExecutionResult Run(string name, DateTimeOffset now, double? position = null, string culture = "zh-CN")
    {
        var compiled = CustomWidgetScriptEngine.Compile(Bundle.LogicJs!);
        Assert.True(compiled.IsSuccess, compiled.ErrorMessage);
        var result = CustomWidgetScriptEngine.Execute(compiled.Compiled!, name, new CustomWidgetScriptExecutionInput
        {
            State = _state, Computed = _computed, Settings = _settings, AllowCopy = true,
            ClockZones = ["local", "America/New_York", "Asia/Kolkata", "Europe/London", "Australia/Lord_Howe"],
            ClockOverride = now, CultureName = culture, I18n = Manifest.I18n[culture],
            Event = new CustomWidgetScriptEventPayload(NormX: position),
            Args = new Dictionary<string, string> { ["c1Label"] = "纽约", ["c2Label"] = "新德里", ["c3Label"] = "伦敦" }
        });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        foreach (var pair in result.StateSet) _state[pair.Key] = pair.Value;
        _computed = result.Computed;
        return result;
    }

    [Fact]
    public void WholeMeeting_AccountsForHalfHourZonesAndDuplicateLocations()
    {
        _settings["city4"] = _settings["city2"];
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        _state["meetingMinutes"] = "30";
        Run("onInit", now);
        Assert.Equal(3, _computed["meetingRows"].GetArrayLength());
        var delhi = _computed["meetingRows"][1];
        Assert.Equal("17:30–18:00", delhi.GetProperty("time").GetString());
        Assert.Equal(2, delhi.GetProperty("level").GetInt32());
        _state["meetingMinutes"] = "60";
        Run("refreshPlanner", now);
        Assert.Equal(1, _computed["meetingRows"][1].GetProperty("level").GetInt32());
    }

    [Fact]
    public void ChoosingATime_PinsTheInstantButLeavesDesktopClocksLive()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 17, 50, TimeSpan.Zero);
        Run("onInit", now);
        Run("chooseHour", now, position: 0.50);
        long target = long.Parse(_state["meetingUnix"], CultureInfo.InvariantCulture);
        Assert.InRange(target, now.ToUnixTimeSeconds() + 11 * 3600, now.ToUnixTimeSeconds() + 14 * 3600);
        string? label = _computed["localRange"].GetString();
        Run("onTick", now.AddMinutes(3));
        Assert.Equal(label, _computed["localRange"].GetString());
        Assert.DoesNotContain("scrubHours", Manifest.Capsule!.Title!, StringComparison.Ordinal);
        Run("jumpBestOverlap", now.AddMinutes(3));
        Assert.Equal(_computed["bestOverlapUnix"].GetInt64().ToString(CultureInfo.InvariantCulture), _state["meetingUnix"]);
        _state["scrubHours"] = "0";
        Run("refreshScrub", now.AddMinutes(4));
        Assert.Equal("0", _state["meetingUnix"]);
    }

    [Fact]
    public void Capsule_UsesLiveLocalTimeAsTheReferenceWhenAnotherCityIsFocused()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        _state["focusSlot"] = "city3";
        _state["focusZone"] = "Europe/London";
        _state["scrubHours"] = "6";
        var context = new CustomWidgetEvaluationContext
        {
            State = _state, Settings = _settings, ClockOverride = now,
            CultureName = "zh-CN", I18n = Manifest.I18n["zh-CN"]
        };
        Assert.Equal("13:00 伦敦", CustomWidgetExpressionEvaluator.Interpolate(Manifest.Capsule!.Title, context));
        string local = now.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        Assert.StartsWith("本地 " + local, CustomWidgetExpressionEvaluator.Interpolate(Manifest.Capsule.Summary, context));
        _state["focusSlot"] = "local";
        _state["focusZone"] = "local";
        Assert.Equal("伦敦 13:00 · 新德里 17:30", CustomWidgetExpressionEvaluator.Interpolate(Manifest.Capsule.Summary, context));
    }

    [Fact]
    public void LocalizedClock_KeepsArabicRangesOrderedAndGivesLongCityNamesTheWholeHeader()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 17, 50, TimeSpan.Zero);
        Run("onInit", now, culture: "ar-SA");
        Assert.True(_computed["isRtl"].GetBoolean());
        Assert.Contains("\u2066" + _computed["bestOverlapRange"].GetString() + "\u2069",
            _computed["bestOverlapWhen"].GetString()!, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(Bundle.ManifestJson);
        var nodes = doc.RootElement.GetProperty("elements");
        var context = new CustomWidgetEvaluationContext
        {
            State = _state, Settings = _settings, Computed = _computed, ClockOverride = now, CultureName = "ar-SA"
        };
        string time = CustomWidgetExpressionEvaluator.Interpolate(
            nodes.GetProperty("txt_hero_time_main").GetProperty("text").GetString(), context);
        Assert.Equal(CustomWidgetUtilityEngine.ResolveTimeZoneFormatted("local", "HH:mm:ss", now, "ar-SA"), time);
        Assert.False(CustomWidgetExpressionEvaluator.EvaluateCondition(
            nodes.GetProperty("txt_hero_time_seconds").GetProperty("when").GetString()!, context));

        var city = new CustomWidgetRecord { Fields = { ["zone"] = "America/Los_Angeles" } };
        foreach (string locale in new[] { "zh-CN", "ja-JP", "ru-RU" })
        {
            var c = context with { CultureName = locale, CurrentItem = city };
            Assert.Equal(locale == "zh-CN", CustomWidgetExpressionEvaluator.EvaluateCondition(
                nodes.GetProperty("txt_city_work_state").GetProperty("when").GetString()!, c));
            Assert.Equal(locale != "zh-CN", CustomWidgetExpressionEvaluator.EvaluateCondition(
                nodes.GetProperty("txt_long_city_work_state").GetProperty("when").GetString()!, c));
        }
    }

    [Fact]
    public void CopyUsesActualLocalDatesAndOffsetOnBothSidesOfSpringForward()
    {
        var now = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
        _state["scrubHours"] = "1.5";
        Run("onInit", now);
        var row = _computed["meetingRows"][0];
        Assert.Equal("01:30–03:30", row.GetProperty("time").GetString());
        Assert.Equal("UTC-05:00 → UTC-04:00", row.GetProperty("utc").GetString());
        var copied = Assert.Single(Run("copyMeetingTimes", now).UiOps, op => op.Type == "copy");
        Assert.Contains("纽约 01:30–03:30 · 2026-03-08 · UTC-05:00 → UTC-04:00", copied.Text);
        Assert.Contains("新德里 12:00–13:00", copied.Text);
    }

    [Fact]
    public void OffsetProjection_ReportsOnlyActualTransitionsIncludingHalfHourChanges()
    {
        const string source = """
            export function onInit(ctx) {
              const zones = ctx.env.clockZones;
              const city = zones['Australia/Lord_Howe'];
              ctx.computed.change = city.transitionUnixMs;
              ctx.computed.next = city.nextOffsetMinutes;
              ctx.computed.fixed = Object.hasOwn(zones.UTC, 'transitionUnixMs');
            }
            """;
        var compiled = CustomWidgetScriptEngine.Compile(source);
        Assert.True(compiled.IsSuccess, compiled.ErrorMessage);
        var now = new DateTimeOffset(2026, 4, 4, 12, 0, 0, TimeSpan.Zero);
        var result = CustomWidgetScriptEngine.Execute(compiled.Compiled!, "onInit", new CustomWidgetScriptExecutionInput
        {
            ClockOverride = now, ClockZones = ["UTC", "Australia/Lord_Howe"]
        });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.False(result.Computed["fixed"].GetBoolean());
        var instant = DateTimeOffset.FromUnixTimeMilliseconds(result.Computed["change"].GetInt64());
        Assert.Equal(630, result.Computed["next"].GetInt32());
        Assert.Equal(660, CustomWidgetUtilityEngine.ResolveTimeZoneSnapshot("Australia/Lord_Howe", instant.AddSeconds(-1)).OffsetMinutes);
        Assert.Equal(630, CustomWidgetUtilityEngine.ResolveTimeZoneSnapshot("Australia/Lord_Howe", instant).OffsetMinutes);
    }
}

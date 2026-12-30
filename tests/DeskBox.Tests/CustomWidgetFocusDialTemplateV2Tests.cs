using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class CustomWidgetFocusDialTemplateV2Tests
{
    private static readonly DateTimeOffset Start = new(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Local));
    private static readonly CustomWidgetTemplateBundle Bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.FocusDialTemplateId);
    private static readonly CustomWidgetManifest Manifest = CustomWidgetManifestParser.Parse(Bundle.ManifestJson).Manifest!.WithLocales(Bundle.Locales);
    private readonly Dictionary<string, string> _state = new(Manifest.State);
    private readonly Dictionary<string, string> _settings = Manifest.Settings.ToDictionary(s => s.Key, s => s.DefaultValue ?? string.Empty);
    private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();

    private CustomWidgetScriptExecutionResult Run(
        string name, int seconds = 0, string? scene = null, string? arg = null,
        double? x = null, double? y = null, bool preview = false)
    {
        var compiled = CustomWidgetScriptEngine.Compile(Bundle.LogicJs!);
        Assert.True(compiled.IsSuccess, compiled.ErrorMessage);
        var result = CustomWidgetScriptEngine.Execute(compiled.Compiled!, name, new CustomWidgetScriptExecutionInput
        {
            State = _state, Computed = _computed, Settings = _settings, I18n = Manifest.I18n["zh-CN"],
            CultureName = "zh-CN", ClockOverride = Start.AddSeconds(seconds), IsPreview = preview,
            Args = scene is null ? null : new Dictionary<string, string> { ["scene"] = scene },
            Event = new CustomWidgetScriptEventPayload(Arg: arg ?? "", X: x, Y: y, IsPressed: name != "onDialPointerUp")
        });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        foreach (var pair in result.StateSet) _state[pair.Key] = pair.Value;
        _computed = result.Computed;
        return result;
    }

    [Fact]
    public void NightMix_RemembersLayerPerSceneAndRestoresBothTracksAfterZero()
    {
        Run("onInit");
        var start = Run("selectSound", scene: "night");
        Assert.Contains(start.DispatchedActions, a => a.Id == "sub" && a.Type == "audio.play" && a.Volume == "34");
        var mixed = Run("setLayer", arg: "20");
        Assert.Contains(mixed.DispatchedActions, a => a.Id == "sub" && a.Value == "14");
        Run("selectSound", scene: "pink");
        Assert.Equal(0, _computed["layerLevel"].GetInt32());
        Run("selectSound", scene: "night");
        Assert.Equal(20, _computed["layerLevel"].GetInt32());
        Assert.Contains(Run("setVolume", arg: "0").DispatchedActions, a => a.Type == "audio.stopAll");
        Assert.Equal("off", _state["noiseMode"]);
        var restored = Run("setVolume", arg: "50");
        Assert.Contains(restored.DispatchedActions, a => a.Type == "audio.play" && a.Id == "ambient" && a.Volume == "50");
        Assert.Contains(restored.DispatchedActions, a => a.Type == "audio.play" && a.Id == "sub" && a.Volume == "10");
    }

    [Fact]
    public void PauseStopsTheSoundAndKeepsRemainingTimeInTheCapsule()
    {
        Run("onInit");
        Run("toggleSession");
        var pause = Run("capsuleQuickAction", 85);
        Assert.Contains(pause.DispatchedActions, a => a.Type == "audio.stopAll");
        Assert.StartsWith("28:35", _computed["capsuleTitle"].GetString()!);
        Assert.Equal("1715", _state["remainingSec"]);
        Assert.Contains(Run("toggleSession", 100).DispatchedActions, a => a.Type == "audio.play");
        Run("onTick", 101);
        Assert.Equal("1714", _state["remainingSec"]);
        var reset = Run("handleSecondaryAction", 102);
        Assert.Contains(reset.DispatchedActions, a => a.Type == "audio.stopAll");
        Assert.Equal("1800", _state["remainingSec"]);
        Assert.Equal("off", _state["noiseMode"]);
    }

    [Fact]
    public void SilentStartAndPreemption_NeverRestartAnUnwantedTrack()
    {
        Run("onInit");
        Run("setVolume", arg: "0");
        Assert.Empty(Run("toggleSession").DispatchedActions);
        Assert.Empty(Run("onTick", 1).DispatchedActions);
        Run("toggleMute", 2);
        Run("onAmbientPreempted", 3);
        Assert.Equal("off", _state["noiseMode"]);
        Run("toggleSession", 5);
        Assert.Empty(Run("toggleSession", 8).DispatchedActions);
        Assert.Empty(Run("onTick", 9).DispatchedActions);
    }

    [Fact]
    public void CenterDragIsNotAClick_AndDialEditsKeepElapsedTime()
    {
        Run("onInit");
        Run("onDialPointerDown", x: 104, y: 69);
        Run("onDialPointerUp", x: 188, y: 10);
        Assert.Equal("false", _state["isRunning"]);
        Run("onDialPointerDown", x: 0, y: 0);
        Assert.Equal("30", _state["durationMin"]);
        Run("onDialPointerDown", x: 104, y: 28);
        Run("onDialPointerUp", x: 104, y: 28);
        Assert.Equal("45", _state["durationMin"]);
        Run("toggleSession");
        Run("setDuration", 600, arg: "30");
        Assert.Equal("1200", _state["remainingSec"]);
        Run("toggleSession", 660);
        Run("setDuration", 680, arg: "15");
        Assert.Equal("240", _state["remainingSec"]);
    }

    [Fact]
    public void Deadline_CreditsOnceAfterSleepWithoutAStaleAlarm()
    {
        Run("onInit");
        Run("toggleSession");
        var recovered = Run("onInit", 2000);
        Assert.Empty(recovered.DispatchedActions);
        Assert.Equal("30", _state["todayMinutes"]);
        Assert.Equal("1", _state["todaySessions"]);
        Run("onTick", 2001);
        Assert.Equal("1", _state["todaySessions"]);
        Run("toggleSession", 2100);
        Run("onTick", 86400);
        Assert.Equal("0", _state["todayMinutes"]);
        Assert.Equal("0", _state["todaySessions"]);
    }

    [Fact]
    public void FadeRespectsQuietVolumeAndTheOptionalChime()
    {
        _settings["endCue"] = "false";
        Run("onInit");
        Run("setVolume", arg: "4");
        Run("toggleSession");
        var fade = Run("onTick", 1798);
        Assert.Contains(fade.DispatchedActions, a => a.Type == "audio.setVolume" && a.Value == "2");
        var finished = Run("onTick", 1800);
        Assert.Contains(finished.DispatchedActions, a => a.Type == "audio.stopAll");
        Assert.DoesNotContain(finished.DispatchedActions, a => a.Type == "audio.cue");
        Assert.Equal("30", _state["todayMinutes"]);
    }
}

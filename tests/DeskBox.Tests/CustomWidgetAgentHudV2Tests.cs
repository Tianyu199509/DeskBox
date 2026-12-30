using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetAgentHudV2Tests
{
    private readonly CustomWidgetWorkspaceValidationResult _template;
    private readonly Dictionary<string, string> _state;
    private readonly Dictionary<string, List<CustomWidgetRecord>> _collections = [];
    private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();
    private DateTimeOffset _now = new(2026, 12, 21, 14, 30, 0, TimeSpan.Zero);

    public CustomWidgetAgentHudV2Tests()
    {
        var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.AgentHudTemplateId);
        _template = CustomWidgetScriptValidator.ValidateWorkspaceBundle(bundle.ManifestJson, bundle.LogicJs, bundle.Locales);
        _state = new(_template.Manifest!.State);
        Run("onInit");
    }

    private void Run(string function, string id = "", string kind = "")
    {
        var r = CustomWidgetScriptEngine.Execute(_template.CompiledScript!, function, new()
        {
            CultureName = "en-US",
            I18n = _template.Manifest!.ResolveI18nDictionary("en-US"),
            State = _state,
            Collections = _collections,
            Computed = _computed,
            ClockOverride = _now,
            WidgetId = "actual-widget-id",
            Args = new Dictionary<string, string> { ["id"] = id, ["kind"] = kind }
        });
        Assert.True(r.IsSuccess, r.ErrorMessage);
        Assert.True(r.Invoked);
        foreach (var (key, value) in r.StateSet) _state[key] = value;
        foreach (var (key, value) in r.DirtyCollections) _collections[key] = value;
        _computed = r.Computed;
    }

    [Fact]
    public void InitialState_DoesNotClaimAConnection_AndCheckOnlyAddsAPing()
    {
        Assert.False(_computed["ready"].GetBoolean());
        Assert.Empty(_collections);
        string command = _computed["cliQuickCmd"].GetString()!;
        Assert.Contains("widget push --id 'actual-widget-id'", command, StringComparison.Ordinal);
        Assert.Contains("--prepend 'events:tag=PING", command, StringComparison.Ordinal);
        Assert.DoesNotContain("--set", command, StringComparison.Ordinal);
        Assert.Contains("deskbox_push_widget_data", _computed["copyPromptText"].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExternalPush_TakesOverFromDemo_AndCancelsStaleConfirmation()
    {
        Run("simulateStep");
        Assert.True(_computed["demo"].GetBoolean());
        Assert.Equal("0", _state["progress"]);
        Assert.Equal("false", _state["isBusy"]);
        Assert.Empty(_collections);
        _state["currentTask"] = "Build";
        Run("onInit");
        Assert.False(_computed["demo"].GetBoolean());
        Assert.Equal("0", _computed["normalizedProgress"].GetString());
        Assert.Equal(_now.ToUnixTimeMilliseconds(), _computed["receivedAt"].GetInt64());
        Assert.Equal(0, _computed["displayEvents"].GetArrayLength());
        _state["status"] = "Running";
        _state["progress"] = "78%";
        _state["isBusy"] = "true";
        _collections["events"] = [new CustomWidgetRecord
        {
            Id = "real", Fields = { ["badge"] = "ERR", ["title"] = "Actual error" }
        }];
        Run("onInit");
        Assert.False(_computed["demo"].GetBoolean());
        Assert.Equal("78%", _computed["percent"].GetString());
        Assert.Equal("real", Assert.Single(_collections["events"]).Id);
        _now = _now.AddMinutes(6);
        Run("onTick");
        Assert.True(_computed["stale"].GetBoolean());
        Run("requestAction", kind: "finish");
        _state["progress"] = "91";
        Run("onInit");
        Run("confirmAction");
        Assert.False(_computed["stale"].GetBoolean());
        Assert.Equal("91", _state["progress"]);
        Run("simulateStep");
        Assert.Equal("91", _state["progress"]);
        Assert.Single(_collections["events"]);
    }

    [Fact]
    public void LegacyDemoRows_AreHiddenWithoutErasingRealPayloadsOrChangingStoredRows()
    {
        _state["demoStage"] = "1";
        _state["progress"] = "25";
        _state["level"] = "info";
        _state["isBusy"] = "true";
        _state["updatedAt"] = "14:02";
        _collections["events"] =
        [
            new() { Id = "sample", Fields = { ["demoStep"] = "1", ["timeText"] = "14:02", ["tone"] = "emerald" } }
        ];
        Run("onInit");
        Assert.False(_computed["ready"].GetBoolean());
        Assert.Equal("0", _state["progress"]);
        Assert.Single(_collections["events"]);
        _collections["events"].Insert(0, new() { Id = "real", Fields =
        {
            ["demoStep"] = "1", ["timeText"] = "14:02", ["tone"] = "emerald", ["title"] = "Real update"
        }});
        Run("onInit");
        Assert.True(_computed["ready"].GetBoolean());
        Assert.Equal(1, _computed["displayEvents"].GetArrayLength());
        Assert.Equal("Real update", _computed["displayEvents"][0].GetProperty("bodyText").GetString());
        Assert.Equal(2, _collections["events"].Count);
    }

    [Fact]
    public void FilterAndUndo_KeepTheOriginalEventIdentityAndOrder()
    {
        _collections["events"] =
        [
            new() { Id = "first", Fields = { ["tag"] = "BUILD", ["text"] = "Compiling" } },
            new() { Id = "issue", Fields = { ["level"] = "warning", ["text"] = "Trace capture delayed" } },
            new() { Id = "last", Fields = { ["tag"] = "INFO", ["text"] = "Ready" } }
        ];
        _state["eventFilter"] = "issues";
        Run("onInit");
        Assert.Equal(1, _computed["displayEvents"].GetArrayLength());
        Assert.Equal("issue", _computed["displayEvents"][0].GetProperty("id").GetString());
        Run("removeEvent", id: "issue");
        Assert.True(_computed["hasUndo"].GetBoolean());
        Run("undoEvent");
        Assert.Equal(new[] { "first", "issue", "last" }, _collections["events"].Select(r => r.Id));
    }
}

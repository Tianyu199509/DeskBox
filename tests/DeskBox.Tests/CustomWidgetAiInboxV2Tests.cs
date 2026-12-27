using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetAiInboxV2Tests
{
    private readonly CustomWidgetWorkspaceValidationResult _bundle;
    private readonly Dictionary<string, string> _state;
    private readonly Dictionary<string, List<CustomWidgetRecord>> _rows = [];
    private readonly Dictionary<string, string> _settings = new() { ["saveHistory"] = "true" };
    private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();

    public CustomWidgetAiInboxV2Tests()
    {
        var template = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.AiInboxStarterId);
        _bundle = CustomWidgetScriptValidator.ValidateWorkspaceBundle(template.ManifestJson, template.LogicJs, template.Locales);
        _state = new(_bundle.Manifest!.State);
        Call("onInit");
    }

    private CustomWidgetScriptExecutionResult Call(string fn, string? response = null, string id = "")
    {
        var result = CustomWidgetScriptEngine.Execute(_bundle.CompiledScript!, fn, new()
        {
            CultureName = "en-US",
            I18n = _bundle.Manifest!.ResolveI18nDictionary("en-US"),
            State = _state,
            Settings = _settings,
            Collections = _rows,
            Computed = _computed,
            IsPreview = true,
            RawSourcePayload = response,
            CallKind = response is null ? CustomWidgetScriptCallKind.UiEvent : CustomWidgetScriptCallKind.JobResult,
            Args = new Dictionary<string, string> { ["id"] = id, ["lang"] = "pt-BR", ["scope"] = "all" }
        });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.Invoked);
        foreach (var (key, value) in result.StateSet) _state[key] = value;
        foreach (var (key, value) in result.DirtyCollections) _rows[key] = value;
        _computed = result.Computed;
        return result;
    }

    [Fact]
    public void CancellationAndEmptyOutput_KeepDraftAndDoNotCreateHistory()
    {
        Assert.Empty(_state["resultText"]);
        Assert.Empty(_state["draft"]);
        _state["draft"] = "Keep this draft";
        Call("prepareDraftRun");
        Call("onAiDone", """{"cancelled":true}""");
        Assert.Equal("Keep this draft", _state["draft"]);
        Assert.Equal("true", _state["isEditingSource"]);
        Assert.Empty(_computed["aiPrompt"].GetString()!);
        Call("prepareDraftRun");
        Call("onAiDone", """{"ok":true,"data":{"result":""}}""");
        Assert.Equal("error", _state["aiStatus"]);
        Assert.Equal("Keep this draft", _state["draft"]);
        Assert.Empty(_rows);
    }

    [Fact]
    public void AutomaticHistoryOff_AllowsExplicitFavoriteAndDeleteRecovery()
    {
        _settings["saveHistory"] = "false";
        _state["draft"] = "concrete";
        Call("prepareDraftRun");
        Call("onAiDone", """{"ok":true,"data":{"result":"specific","pos":"adj."}}""");
        Assert.Empty(_rows);
        Assert.DoesNotContain("specific", _computed["capsuleSummary"].GetString(), StringComparison.Ordinal);
        Call("toggleCurrentStar");
        string id = Assert.Single(_rows["items"]).Id;
        Call("removeHistoryItem", id: id);
        Assert.Empty(_rows["items"]);
        Call("undoHistoryDelete");
        Call("loadHistoryItem", id: id);
        Assert.Equal("true", _computed["isDictResult"].GetString());
        Assert.Empty(Call("setOverrideLang").DispatchedActions);
        Assert.Equal("concrete", _state["draft"]);
        Call("clearHistory");
        Assert.Single(_rows["items"]);
        Call("confirmHistoryClear");
        Assert.Empty(_rows["items"]);
    }

    [Fact]
    public void PartialTodoSync_RetriesOnlyPendingRowsAndNeverRepeatsSuccessfulAdds()
    {
        _state["mode"] = "todos";
        _state["draft"] = "Plan tasks";
        Call("prepareDraftRun");
        Call("onAiDone", """{"ok":true,"data":{"result":"- [ ] Alpha\n- [ ] Beta\n- [x] Done"}}""");
        var first = Call("syncTodosToDeskBox");
        Assert.Equal(2, first.DispatchedActions.Count(a => a.Type == "todo.add"));
        Call("markTodoSynced", id: "t0");
        Call("finishTodoSync");
        Assert.Equal("false", _state["todosSynced"]);
        var second = Call("syncTodosToDeskBox");
        var pending = Assert.Single(second.DispatchedActions, a => a.Type == "todo.add");
        Assert.Equal("Beta", CustomWidgetExpressionEvaluator.Interpolate(pending.Title, new() { Computed = _computed }));
        Call("markTodoSynced", id: "t1");
        Call("finishTodoSync");
        Call("loadHistoryItem", id: _state["resultId"]);
        Assert.Equal("true", _state["todosSynced"]);
        Assert.Empty(Call("syncTodosToDeskBox").DispatchedActions);
    }
}

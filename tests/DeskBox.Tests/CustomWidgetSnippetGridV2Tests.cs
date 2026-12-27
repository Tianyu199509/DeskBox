using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetSnippetGridV2Tests
{
    private sealed class Hub
    {
        private readonly CustomWidgetWorkspaceValidationResult _bundle;
        private readonly Dictionary<string, List<CustomWidgetRecord>> _rows = [];
        private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();
        public Dictionary<string, string> State { get; } = [];
        public List<CustomWidgetRecord> Items => _rows["snippets"];

        public Hub()
        {
            var template = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.SnippetGridTemplateId);
            _bundle = CustomWidgetScriptValidator.ValidateWorkspaceBundle(template.ManifestJson, template.LogicJs, template.Locales);
            Call("onInit");
        }

        public CustomWidgetScriptExecutionResult Call(string fn, string id = "", string mode = "")
        {
            var result = CustomWidgetScriptEngine.Execute(_bundle.CompiledScript!, fn, new()
            {
                CultureName = "en-US",
                I18n = _bundle.Manifest!.ResolveI18nDictionary("en-US"),
                State = State,
                Collections = _rows,
                Computed = _computed,
                Args = new Dictionary<string, string> { ["id"] = id, ["mode"] = mode }
            });
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.True(result.Invoked);
            foreach (var (key, value) in result.StateSet) State[key] = value;
            foreach (var (key, value) in result.DirtyCollections) _rows[key] = value;
            _computed = result.Computed;
            return result;
        }
    }

    [Fact]
    public void Search_RefreshKeepsQueryAndEnterRequiresOneMatchingTile()
    {
        var hub = new Hub();
        hub.Call("toggleSearch");
        hub.State["query"] = "git";
        // Native Input reprojects the manifest via onInit before onChange.
        hub.Call("onInit");
        Assert.Equal(3, hub.Call("searchChanged").Computed["tiles"].GetArrayLength());
        Assert.Equal("", hub.Call("prepareSnippet", mode: "search").Computed["activationKind"].GetString());
        hub.State["query"] = "GIT status";
        hub.Call("onInit");
        var action = hub.Call("prepareSnippet", mode: "search");
        Assert.Equal("copy", action.Computed["activationKind"].GetString());
        Assert.Equal("git status -sb", action.Computed["activationBody"].GetString());
        Assert.Equal("", hub.State["lastFeedback"]);
        hub.Call("markUsed");
        Assert.NotEmpty(hub.State["lastFeedback"]);
    }

    [Fact]
    public void Editor_PreservesMultilineTextAndOnlyExpandsOptedInPlaceholders()
    {
        var hub = new Hub();
        hub.Call("beginSnippet");
        hub.State["draftBody"] = "  ";
        Assert.Empty(hub.Call("addSnippet").DispatchedActions);
        Assert.NotEmpty(hub.State["editorError"]);
        const string content = "  {date}\n  {time}  ";
        hub.State["draftBody"] = content;
        hub.State["draftPinned"] = "true";
        hub.Call("addSnippet");
        var raw = hub.Call("prepareSnippet", mode: "capsule").Computed;
        Assert.Equal(content, raw["activationBody"].GetString());
        hub.Call("beginSnippet", hub.Items[0].Id);
        hub.State["draftDynamic"] = "true";
        hub.Call("addSnippet");
        var resolved = hub.Call("prepareSnippet", mode: "capsule").Computed;
        Assert.Matches(@"^  \d{4}-\d{2}-\d{2}\n  \d{2}:\d{2}  $", resolved["activationBody"].GetString());
        Assert.Equal(content, hub.Items[0].GetField("body"));
    }

    [Fact]
    public void LargeCollection_RefusesOversizedDeltaWithoutClosingOrDiscardingDraft()
    {
        var hub = new Hub();
        hub.Items.Clear();
        for (int i = 0; i < 99; i++)
        {
            hub.Items.Add(new CustomWidgetRecord
            {
                Id = $"saved-{i}",
                Fields = { ["title"] = "Sample", ["body"] = new string('x', 5120), ["group"] = "daily", ["kind"] = "copy" }
            });
        }
        hub.State["draftBody"] = "Keep this draft";
        var result = hub.Call("addSnippet");
        Assert.Empty(result.DispatchedActions);
        Assert.Empty(result.DirtyCollections);
        Assert.Equal("Keep this draft", hub.State["draftBody"]);
        Assert.NotEmpty(hub.State["editorError"]);
        Assert.Equal("saved-98", hub.Items[^1].Id);
    }

    [Fact]
    public void UndoAndRestoreMissingSamples_NeverReplaceCustomTilesOrEdits()
    {
        var hub = new Hub();
        hub.Call("beginSnippet", "d-tax");
        hub.State["draftBody"] = "already customized";
        hub.Call("addSnippet");
        hub.Call("beginSnippet");
        hub.State["draftBody"] = "custom tile";
        hub.Call("addSnippet");
        string id = hub.Items[0].Id;
        hub.Call("removeSnippet", "d-dl");
        hub.Call("removeSnippet", id);
        hub.Call("undoDelete");
        Assert.Equal(id, hub.Items[0].Id);
        hub.Call("resetSnippets");
        Assert.Equal(19, hub.Items.Count);
        Assert.Contains(hub.Items, row => row.Id == id && row.GetField("body") == "custom tile");
        Assert.Contains(hub.Items, row => row.Id == "d-tax" && row.GetField("body") == "already customized");
        Assert.Single(hub.Items, row => row.Id == "d-dl");
    }
}

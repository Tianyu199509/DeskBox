using System.Text.Json;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetDevToolboxV2Tests
{
    private sealed class Toolbox(string initial = "", string clipboard = "", string tab = "daily")
    {
        private readonly CustomWidgetWorkspaceValidationResult _bundle = Load();
        private IReadOnlyDictionary<string, JsonElement> _computed = new Dictionary<string, JsonElement>();
        public Dictionary<string, string> State { get; } = new()
        {
            ["draft"] = initial,
            ["activeTab"] = tab
        };

        public string Draft => State["draft"];

        public CustomWidgetScriptExecutionResult Call(string action, string? op = null)
        {
            var result = CustomWidgetScriptEngine.Execute(_bundle.CompiledScript!, action, new()
            {
                CultureName = "en-US",
                I18n = _bundle.Manifest!.ResolveI18nDictionary("en-US"),
                Clipboard = CustomWidgetClipboardSnapshot.CreateFromText(clipboard),
                Settings = new Dictionary<string, string> { ["autoCopyResult"] = "false" },
                TimeoutMs = action == "onInit" ? CustomWidgetScriptEngine.DefaultInitOrSourceTimeoutMs
                    : CustomWidgetScriptEngine.DefaultActionTimeoutMs,
                State = State,
                Computed = _computed,
                Args = op is null ? null : new Dictionary<string, string> { ["op"] = op },
                AllowCopy = true
            });
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.True(result.Invoked);
            foreach (string key in result.StateRemoved) State.Remove(key);
            foreach (var (key, value) in result.StateSet) State[key] = value;
            _computed = result.Computed;
            return result;
        }

        private static CustomWidgetWorkspaceValidationResult Load()
        {
            var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.DevToolboxTemplateId);
            return CustomWidgetScriptValidator.ValidateWorkspaceBundle(bundle.ManifestJson, bundle.LogicJs, bundle.Locales);
        }
    }

    [Theory]
    [InlineData("daily", "Dedupe lines")]
    [InlineData("encode", "URL Decode")]
    [InlineData("json", "Format JSON")]
    [InlineData("gen", "Timestamp ↔ Date")]
    public void Samples_RecommendAToolAndRoundTripThroughUndoAndRedo(string tab, string recommendation)
    {
        var box = new Toolbox(tab: tab);
        box.Call("onInit");
        var sample = box.Call("runPrimary");
        string original = box.Draft;
        Assert.NotEmpty(original);
        Assert.Empty(sample.UiOps);
        Assert.Equal(recommendation, sample.Computed["primaryLabel"].GetString());
        box.Call("runPrimary");
        string transformed = box.Draft;
        Assert.NotEqual(original, transformed);
        box.Call("undoStep");
        Assert.Equal(original, box.Draft);
        box.Call("redoStep");
        Assert.Equal(transformed, box.Draft);
        box.Call("undoStep");
        box.State["draft"] = "new text";
        Assert.Equal("false", box.Call("onDraftChange").Computed["canRedo"].GetString());
        box.Call("redoStep");
        Assert.Equal("new text", box.Draft);
    }

    [Fact]
    public void JsonFormatting_PreservesOriginalTokensAndFailedCapsuleActionDoesNotCopy()
    {
        const string source = """{"id":123456789012345678901,"a":2.00,"id":1e+09,"7":" \" x,{}","q":[{},[]]}""";
        var box = new Toolbox(source);
        box.Call("runTransform", "jsonPretty");
        Assert.Contains("\n  \"id\": 123456789012345678901", box.Draft, StringComparison.Ordinal);
        box.Call("runTransform", "jsonMinify");
        Assert.Equal(source, box.Draft);

        const string invalid = "{\r  \"a\": 1,\r}";
        box.State["draft"] = invalid;
        box.Call("onDraftChange");
        var failed = box.Call("runCapsuleAction");
        Assert.Equal("true", failed.Computed["hasError"].GetString());
        Assert.Contains("Line 3", box.State["errorMsg"], StringComparison.Ordinal);
        Assert.DoesNotContain(failed.UiOps, op => op.Type == "copy");
        Assert.Equal(invalid, box.Draft);
    }

    [Fact]
    public void ClipboardDetection_HidesContentsAndRespectsDismissalInCapsule()
    {
        const string clipboard = """{"value":"private-sample"}""";
        var box = new Toolbox(clipboard: clipboard);
        var first = box.Call("onInit");
        Assert.Equal("true", first.Computed["showClipBanner"].GetString());
        Assert.DoesNotContain("private-sample", first.Computed["clipPreview"].GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-sample", first.Computed["capsuleSummary"].GetString(), StringComparison.Ordinal);
        box.Call("dismissClipboard");
        Assert.DoesNotContain(box.State.Values, val => val.Contains("private-sample", StringComparison.Ordinal));
        box.Call("runCapsuleAction");
        Assert.Matches("^[0-9a-f-]{36}$", box.Draft);
        box.Call("pasteClipboard");
        Assert.Equal(clipboard, box.Draft);
        box.Call("undoStep");
        Assert.Matches("^[0-9a-f-]{36}$", box.Draft);
        box.Call("clearWorkspace");
        Assert.Equal("[]", box.State["historyJson"]);
        Assert.Equal("[]", box.State["redoJson"]);
    }

    [Fact]
    public void FullClipboardSizedText_HasAccurateMetricsAndSurvivesOversizedConversions()
    {
        string source = new('中', 65536);
        var box = new Toolbox(source);
        Assert.Equal("65536 chars · 196608 B · 1 ln", box.Call("onInit").Computed["statusMetrics"].GetString());
        var result = box.Call("runTransform", "base64Encode");
        Assert.Equal(source, box.Draft);
        Assert.Equal("true", result.Computed["hasError"].GetString());
        Assert.Equal("false", result.Computed["canUndo"].GetString());
        Assert.Empty(result.UiOps);
    }

    [Fact]
    public void MillisecondsAndColor_HaveCopyableInspectorValuesAndRealTabs()
    {
        var time = new Toolbox(clipboard: "1700000000123", tab: "time");
        time.Call("onInit");
        Assert.Equal("gen", time.State["activeTab"]);
        var parsed = time.Call("loadClipboard");
        Assert.Equal("1700000000123", parsed.Computed["detailRows"][1].GetProperty("value").GetString());
        time.Call("runPrimary");
        Assert.Equal("1700000000123", time.Draft);
        var color = new Toolbox(clipboard: "#88BBDD");
        var details = color.Call("loadClipboard");
        Assert.Equal("gen", color.State["activeTab"]);
        Assert.Equal("rgb(136, 187, 221)", details.Computed["detailRows"][1].GetProperty("value").GetString());
    }
}

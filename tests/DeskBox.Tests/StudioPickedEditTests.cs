using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Controls.Studio;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioPickedEditTests
{
    private static WidgetPreviewBundle Sample(string node, CustomWidgetLocaleCatalog? locales = null) =>
        new("""{"schemaVersion":1,"id":"custom.picked","name":"Test","root":"body","elements":{"body":{"type":"Stack","children":["a","b"]},"b":{"type":"Text","text":"other"},"a":"""
            + node + "}}", "export function onInit(ctx) {}", locales);

    [Theory]
    [InlineData("Text", "text")]
    [InlineData("Badge", "text")]
    [InlineData("Button", "text")]
    [InlineData("Toggle", "label")]
    [InlineData("CheckBox", "title")]
    [InlineData("TextArea", "placeholder")]
    [InlineData("Input", "placeholder")]
    public void DirectEditChangesOnlyTheLiteral(string type, string property)
    {
        var widget = Sample(new JsonObject { ["type"] = type, [property] = "Before" }.ToJsonString());
        var action = StudioPickedEdit.Resolve(widget, "#a", "en-US", []);
        Assert.NotNull(action);
        var updated = action.Replace(widget, "en-US", "After");
        var expected = JsonNode.Parse(widget.Manifest)!;
        expected["elements"]!["a"]![property] = "After";
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(updated.Manifest)));
        Assert.Equal(widget.Logic, updated.Logic);
        Assert.Null(updated.Locales);
        Assert.Throws<InvalidOperationException>(() => action.Replace(updated, "en-US", "stale"));
        Assert.Throws<InvalidOperationException>(() => action.Replace(widget, "en-US", "${state.n}"));
    }

    [Theory]
    [InlineData("""{"type":"Text","text":"${state.n}"}""")]
    [InlineData("""{"type":"Button","text":"Add ${$settings.cup} ml"}""")]
    [InlineData("""{"type":"Text","text":"${$computed.total} / ${$settings.goal}"}""")]
    [InlineData("""{"type":"Text","bind":"state.n","text":"Before"}""")]
    [InlineData("""{"type":"Text","spans":[],"text":"Before"}""")]
    [InlineData("""{"type":"Text","text":"@i18n:title"}""")]
    [InlineData("""{"type":"Text","text":"${$i18n.missing}"}""")]
    [InlineData("""{"type":"Component","text":"Before"}""")]
    [InlineData("""{"type":"List","text":"Before"}""")]
    public void NeverOverwriteDataExpressionsOrComponentInternals(string node) =>
        Assert.Null(StudioPickedEdit.Resolve(Sample(node), "#a", "zh-CN", []));

    [Fact]
    public void LabelsInRepeatedRowsOrSharedContainersStayInChat()
    {
        var widget = Sample("""{"type":"List","itemTemplate":"row"}""");
        var root = JsonNode.Parse(widget.Manifest)!;
        var elements = root["elements"]!.AsObject();
        elements["row"] = JsonNode.Parse("""{"type":"Card","child":"caption"}""");
        elements["caption"] = JsonNode.Parse("""{"type":"Text","text":"Details"}""");
        Assert.Null(StudioPickedEdit.Resolve(widget with { Manifest = root.ToJsonString() }, "#caption", "en-US", []));
        elements["a"] = JsonNode.Parse("""{"type":"Stack","children":["row","row"]}""");
        Assert.Null(StudioPickedEdit.Resolve(widget with { Manifest = root.ToJsonString() }, "#caption", "en-US", []));
    }

    [Theory]
    [InlineData("+${$settings.cup}")]
    [InlineData("/ ${$settings.cup} ml")]
    [InlineData("${settings.cup}")]
    public void DirectSettingOpensOnlyTheDeclaredNonSecretField(string value)
    {
        var widget = Sample(new JsonObject { ["type"]="Button", ["text"]=value }.ToJsonString());
        var def = new CustomWidgetSettingDefinition("cup", "number", "Cup", "250", []);
        var pick = StudioPickedEdit.Resolve(widget, "#a", "zh-CN", [def]);
        Assert.NotNull(pick);
        Assert.Equal("cup", pick.SettingKey);
        Assert.Throws<InvalidOperationException>(() => pick.Replace(widget, "zh-CN", "300"));
        Assert.Null(StudioPickedEdit.Resolve(widget, "#a", "zh-CN", [def with { Type = "secret" }]));
        Assert.Null(StudioPickedEdit.Resolve(widget, "#a", "zh-CN", [def with { Key = "cup2" }]));
    }

    [Theory]
    [InlineData("""[{"key":"cup","label":"Cup","type":"number","default":250,"min":50,"max":1000,"step":25}]""")]
    [InlineData("""{"cup":{"label":"Cup","type":"number","default":250,"min":50,"max":1000,"step":25}}""")]
    public void NumericShortcutsPreserveTemplateRangeAndStep(string settings)
    {
        var root = JsonNode.Parse(Sample("""{"type":"Text","text":"Cup"}""").Manifest)!;
        root["settings"] = JsonNode.Parse(settings);
        var manifest = CustomWidgetManifestParser.Parse(root.ToJsonString()).Manifest!;
        var field = Assert.Single(manifest.ResolveLocalizedSettings("zh-CN"));
        Assert.Equal(50d, field.Minimum);
        Assert.Equal(1000d, field.Maximum);
        Assert.Equal(25d, field.Step);
    }

    [Fact]
    public void CosmeticTipsAreDetailsButBlockingOrBehavioralIssuesStayVisible()
    {
        var tip = new StudioRepairIssueItem("visual.alignment", "4 DIP", null, true, false, "title");
        Assert.True(StudioHealthRepairPlanner.IsVisualSuggestion(tip));
        Assert.False(StudioHealthRepairPlanner.IsVisualSuggestion(tip with { IsBlocking = true }));
        Assert.False(StudioHealthRepairPlanner.IsVisualSuggestion(tip with { Code = "visual.contrast" }));
        Assert.False(StudioHealthRepairPlanner.IsVisualSuggestion(tip with { Code = "visual.target" }));
        Assert.False(StudioHealthRepairPlanner.IsVisualSuggestion(tip with { Code = "layout.render_overlap" }));
        Assert.False(StudioHealthRepairPlanner.IsVisualSuggestion(tip with { Code = "validation.warning" }));
    }

    [Fact]
    public void LocalizedEditKeepsBindingsOtherCulturesAndSharedLabels()
    {
        var locales = new CustomWidgetLocaleCatalog(null, new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["zh-CN"] = new Dictionary<string, string> { ["title"]="阅读" },
            ["en-US"] = new Dictionary<string, string> { ["title"]="Read" }
        });
        var source = Sample("""{"type":"Text","text":"${$i18n.title}"}""", locales);
        var pick = StudioPickedEdit.Resolve(source, "#a", "zh-CN", []);
        Assert.NotNull(pick);
        var next = pick.Replace(source, "zh-CN", "今日阅读");
        Assert.Equal(source.Manifest, next.Manifest);
        Assert.Equal("今日阅读", next.Locales!.Locales["zh-CN"]["title"]);
        Assert.Equal("Read", next.Locales.Locales["en-US"]["title"]);
        Assert.Equal("阅读", source.Locales!.Locales["zh-CN"]["title"]);
        Assert.Null(StudioPickedEdit.Resolve(source, "#a", "ko-KR", []));
        Assert.Null(StudioPickedEdit.Resolve(source with { Manifest=source.Manifest.Replace("other","A ${$i18n.title}") }, "#a", "zh-CN", []));
        Assert.NotNull(StudioPickedEdit.Resolve(source with { Manifest=source.Manifest.Replace("other","${$i18n.titleSuffix}") }, "#a", "zh-CN", []));
    }
}

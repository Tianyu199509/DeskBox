using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioManualDraftTests
{
    private static WidgetVisualEdit Fresh() => new(WidgetVisualEdit.Blank("Tests"));

    [Fact]
    public void ComponentShortlistStillIncludesTableAndOnlyContainsSupportedTypes()
    {
        var common = StudioManualEditPolicy.CommonComponents;
        Assert.Equal(6, common.Length);
        Assert.Equal(common.Length, common.Distinct().Count());
        Assert.Contains("Table", common);
        Assert.All(common, type => Assert.Contains(type, WidgetVisualEdit.Palette));
    }

    [Theory]
    [InlineData("Stack", false)]
    [InlineData("Grid", false)]
    [InlineData("Card", false)]
    [InlineData("Spacer", false)]
    [InlineData("Divider", false)]
    [InlineData("Input", true)]
    [InlineData("Text", true)]
    [InlineData("Button", true)]
    [InlineData("Table", true)]
    public void ContentListHidesStructureByDefault(string type, bool expected)
    {
        Assert.Equal(expected, StudioManualEditPolicy.IsContent(type));
        if (!expected) Assert.False(StudioManualEditPolicy.HasBindingEditor(type));
    }

    [Fact]
    public void TextStartsWithOnlyTheThreeCommonFields()
    {
        var keys = WidgetVisualEdit.Fields.Keys.Concat(["text", "icon", "fontSize", "width", "height", "collapseBelow"]);
        var common = keys.Where(key => StudioManualEditPolicy.IsCommonField("Text", key)).Order().ToArray();
        Assert.Equal(["color", "fontSize", "text"], common);
    }

    [Fact]
    public void TryModeIsRelevantForActionsAndInputsButNotPlainText()
    {
        var edit = Fresh();
        edit.Add("body", "Text");
        Assert.False(StudioManualEditPolicy.CanTry(edit.Elements));
        string id = edit.Add("body", "Button");
        edit.Node(id)!["onClick"] = new JsonObject { ["type"] = "state.increment", ["key"] = "pages" };
        Assert.True(StudioManualEditPolicy.CanTry(edit.Elements));
        edit.Remove(id);
        edit.Add("body", "Input");
        Assert.True(StudioManualEditPolicy.CanTry(edit.Elements));
    }

    [Fact]
    public void ContinuousTypingIsOneUndoStepAndNewEditsClearRedo()
    {
        var edit = Fresh();
        string id = edit.Add("body", "Text", text: "first");
        var history = new StudioManualDraft(edit, "zh-CN");
        foreach (var text in new[] { "今", "今日", "今日阅读" })
            history.Update(id, () => edit.Set(id, "text", text), "text");
        Assert.Equal(id, history.Travel(id, false));
        Assert.Equal("first", edit.Node(id)!["text"]!.ToString());
        Assert.False(history.CanUndo);
        Assert.True(history.CanRedo);
        history.Travel(id, true);
        Assert.Equal("今日阅读", edit.Node(id)!["text"]!.ToString());
        history.EndTyping();
        history.Update(id, () => edit.Set(id, "text", "two"), "text");
        history.Travel(id, false);
        Assert.Equal("今日阅读", edit.Node(id)!["text"]!.ToString());
        history.Update(id, () => edit.Set(id, "fontSize", 24));
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void FailedChangeKeepsPreviousDraftAndHistory()
    {
        var edit = Fresh();
        var history = new StudioManualDraft(edit, "zh-CN");
        string child = history.Change("body", () => edit.Add("body", "Text"));
        Assert.Throws<ArgumentException>(() => history.Change(child, () =>
        {
            edit.Add("body", "Button");
            return edit.MoveSibling(child, -1);
        }));
        Assert.Equal([child], edit.Children("body"));
        Assert.Equal("body", history.Travel(child, false));
        Assert.Empty(edit.Children("body"));
        Assert.False(history.HasChanges);
    }

    [Fact]
    public void EditsUseActualToggleLabelsAndInputPlaceholdersWithoutBreakingBindings()
    {
        var edit = Fresh();
        string toggle = edit.Add("body", "Toggle");
        string input = edit.Add("body", "Input");
        edit.Set(toggle, "text", "Use color");
        edit.Set(input, "placeholder", "Your name");
        Assert.Equal("Use color", edit.Node(toggle)!["label"]!.ToString());
        Assert.Null(edit.Node(toggle)!["text"]);
        Assert.Equal("Your name", edit.Node(input)!["placeholder"]!.ToString());
        Assert.NotNull(edit.Node(input)!["bind"]);
        Assert.NotNull(edit.Build(null));
        edit.Node(toggle)!["label"] = "${state.name}";
        Assert.True(StudioManualEditPolicy.IsDynamic(edit.Node(toggle)!, "text"));
        Assert.Throws<ArgumentException>(() => edit.Set(toggle, "text", "other"));
    }

    private static WidgetVisualEdit Localized()
    {
        var edit = Fresh();
        string id = edit.Add("body", "Text", "title");
        edit.Node(id)!["text"] = "${$i18n.title}";
        var catalog = new CustomWidgetLocaleCatalog(null, new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["zh-CN"] = new Dictionary<string, string> { ["title"] = "阅读" },
            ["en-US"] = new Dictionary<string, string> { ["title"] = "Read" }
        });
        return new WidgetVisualEdit(new WidgetPreviewBundle(edit.Document.ToJsonString(), null, catalog));
    }

    [Fact]
    public void TranslatedTextKeepsTheKeyAndOtherLocalesAcrossUndoAndRedo()
    {
        var edit = Localized();
        var history = new StudioManualDraft(edit, "zh-CN");
        Assert.True(history.TryReadTranslation("${$i18n.title}", out string key, out string text));
        Assert.Equal("阅读", text);
        history.Update("title", () => history.SetTranslation(key, "今日阅读"), "text");
        Assert.True(history.HasChanges);
        var saved = history.Build();
        Assert.Equal("今日阅读", saved.Locales!.Locales["zh-CN"]["title"]);
        Assert.Equal("Read", saved.Locales.Locales["en-US"]["title"]);
        Assert.Equal("阅读", edit.Source.Locales!.Locales["zh-CN"]["title"]);
        Assert.Equal("${$i18n.title}", edit.Node("title")!["text"]!.ToString());
        history.Travel("title", false);
        Assert.False(history.HasChanges);
        Assert.Equal("阅读", history.Build().Locales!.Locales["zh-CN"]["title"]);
        history.Travel("title", true);
        Assert.Equal("今日阅读", history.Build().Locales!.Locales["zh-CN"]["title"]);
    }

    [Fact]
    public void UnrelatedTranslationPrefixesDoNotBlockEditingTheCurrentLabel()
    {
        var edit = Localized();
        string child = edit.Add("body", "Text");
        edit.Node(child)!["text"] = "${$i18n.titleSuffix}";
        var history = new StudioManualDraft(edit, "zh-CN");
        Assert.True(history.TryReadTranslation("${$i18n.title}", out _, out _));
        edit.Node(child)!["text"] = "A ${$i18n.title}";
        Assert.False(history.TryReadTranslation("${$i18n.title}", out _, out _));
    }

    [Fact]
    public void UndoingAControlChangeKeepsThePrecedingTranslationUntilTheNextUndo()
    {
        var edit = Localized();
        var history = new StudioManualDraft(edit, "zh-CN");
        history.Update("title", () => history.SetTranslation("title", "阅读记录"), "text");
        string button = history.Change("title", () => edit.Add("body", "Button"));
        Assert.Equal("title", history.Travel(button, false));
        Assert.Null(edit.Node(button));
        Assert.Equal("阅读记录", history.Build().Locales!.Locales["zh-CN"]["title"]);
        history.Travel("title", false);
        Assert.False(history.HasChanges);
    }

    [Fact]
    public void SharedOrComputedTextIsNotOfferedAsAnEditableLiteral()
    {
        var edit = Localized();
        var history = new StudioManualDraft(edit, "zh-CN");
        string copy = edit.Duplicate("title");
        Assert.False(history.TryReadTranslation("${$i18n.title}", out _, out _));
        Assert.False(history.TryReadTranslation("${state.pages} 页", out _, out _));
        Assert.True(StudioManualEditPolicy.IsDynamic(edit.Node(copy)!, "text"));
        Assert.False(new StudioManualDraft(edit,"ko-KR").TryReadTranslation("${$i18n.title}", out _, out _));
    }
}

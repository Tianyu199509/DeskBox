using System.Text.Json;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioNativePresentationTests
{
    [Fact]
    public void ClientPickerPrioritizesRealUseAndKeepsIncompatibleRoutesSeparate()
    {
        var ordered = McpClientCatalog.Order("Claude Code", new HashSet<string> { "vscode" });
        Assert.Equal("claude-code", ordered[0].Id);
        Assert.Equal("vscode", ordered[1].Id);
        Assert.False(McpClientCatalog.Matches(ordered.Single(c => c.Id == "claude"), "Claude Code"));
        Assert.Equal(ordered.Count, ordered.Select(c => c.Id).Distinct().Count());
        Assert.Equal(["cursor", "vscode"], McpClientCatalog.Clients.Where(c => c.Action == McpSetupAction.Import)
            .Select(c => c.Id).ToArray());
        foreach (var client in ordered)
        {
            string snippet = McpClientCatalog.Snippet(client, @"C:\Desk Box\DeskBox.exe", false);
            if (client.Id == "chatgpt")
            {
                Assert.Equal(McpSetupAction.Guide, client.Action);
                Assert.Empty(snippet);
                continue;
            }
            Assert.Contains("--mcp", snippet);
            if (client.Action == McpSetupAction.CopyCommand)
            {
                Assert.DoesNotContain("\n", snippet);
                Assert.StartsWith(client.Id == "claude-code" ? "claude " : "gemini ", snippet);
            }
            if (client.Format is McpConfigFormat.StandardJson or McpConfigFormat.VsCodeJson)
            {
                using var json = JsonDocument.Parse(snippet);
                string key = client.Id == "vscode" ? "servers" : "mcpServers";
                Assert.Equal(@"C:\Desk Box\DeskBox.exe",
                    json.RootElement.GetProperty(key).GetProperty("deskbox").GetProperty("command").GetString());
            }
        }
    }

    [Fact]
    public void HistoryCountsAddedTranslationsAndNeverUsesTheMenuLabel()
    {
        const string raw = """{"name":"Example","root":"a","elements":{"a":{"type":"Text","text":"OK"}}}""";
        var initial = new StudioPersistedRevision
        {
            RevisionId = "one", ManifestJson = raw, ManifestSha256 = "a",
            Locales = CustomWidgetLocaleCatalog.Empty.WithLocale("en-US", new Dictionary<string,string> { ["title"]="A" })
        };
        var added = initial with { Locales = initial.Locales.WithLocale("de-DE", new Dictionary<string,string> { ["title"]="B" }) };
        var edited = added with { Locales = added.Locales!.WithLocale("de-DE", new Dictionary<string,string> { ["title"]="C" }) };
        foreach (var locale in CustomWidgetLocaleCatalog.SupportedLocales)
        {
            string label = StudioRevisionSummary.Describe(initial, added, locale.Code, "fallback");
            Assert.Contains("1", label);
            Assert.DoesNotContain("…", label);
            string changed = StudioRevisionSummary.Describe(added, edited, locale.Code, "fallback");
            Assert.DoesNotContain("CustomWidget.", changed);
            Assert.DoesNotContain("…", changed);
            Assert.NotEqual(label, changed);
            Assert.NotEqual("fallback", changed);
        }
    }

    [Theory]
    [InlineData(51, 50)]
    [InlineData(362.5, 375)]
    [InlineData(2200, 1000)]
    [InlineData(-23, 50)]
    [InlineData(double.NaN, 300)]
    public void FormNumberEntryRespectsSliderStepsLimitsAndClearedValue(double typed, double expected) =>
        Assert.Equal(expected, WidgetPopoverLayout.Snap(typed, 50, 1000, 25, 300));

    [Fact]
    public void FooterInferencePreservesConditionalAndCustomLayouts()
    {
        var field = new CustomWidgetNodeSpec { Type = "Input" };
        var submit = new CustomWidgetNodeSpec
        {
            Type = "Button", OnClick = [new("state.set", Key:"value", Value:"done"), new("popover.close")]
        };
        var stack = new CustomWidgetNodeSpec { Type="Stack", Children=[field,submit] };
        Assert.True(WidgetPopoverLayout.PlainColumn(stack));
        Assert.True(WidgetPopoverLayout.IsFooter(submit));
        Assert.False(WidgetPopoverLayout.IsFooter(submit with { When = "state.visible" }));
        Assert.False(WidgetPopoverLayout.IsFooter(field));
        Assert.False(WidgetPopoverLayout.PlainColumn(stack with { Orientation="horizontal" }));
        Assert.False(WidgetPopoverLayout.PlainColumn(stack with { Background="#ffeedd" }));
        Assert.False(WidgetPopoverLayout.PlainColumn(stack with { OnClick=[new("state.toggle")] }));
        Assert.False(WidgetPopoverLayout.PlainColumn(stack with { When="state.visible" }));
        Assert.Equal((240d,316d), WidgetPopoverLayout.WidthRange(new CustomWidgetNodeSpec { Width = 288 }));
        Assert.Equal((240d,300d), WidgetPopoverLayout.WidthRange(new CustomWidgetNodeSpec { Width = 500, MaxWidth = 300 }));
    }
}

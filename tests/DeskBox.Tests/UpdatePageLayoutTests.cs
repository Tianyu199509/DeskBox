using DeskBox.Models;
using DeskBox.ViewModels;
using System.Xml.Linq;

namespace DeskBox.Tests;

public sealed class UpdatePageLayoutTests
{
    [Theory]
    [InlineData("**图标与缩略图** — 修复白纸图标。新增 WebP 预览。", "图标与缩略图 — 修复白纸图标。")]
    [InlineData("- **Files** in `1.6.4` load faster. Next fix.", "Files in 1.6.4 load faster.")]
    [InlineData("# Changes\n\n- [Details](https://example.com) and *more*", "Details and more")]
    [InlineData("One short line", "One short line")]
    public void PreviewUsesReadableFirstSentence(string markdown, string expected)
    {
        var manifest = new AppUpdateManifest { Summary = { ["en-US"] = markdown } };
        Assert.Equal(expected, UpdateNotesPreview.Create(manifest, "en-US"));
        Assert.Equal(markdown, manifest.Summary["en-US"]);
    }

    [Fact]
    public void WithoutSummary_UsesLocalizedNotesAndRetainsFullBody()
    {
        var manifest = new AppUpdateManifest
        {
            ReleaseNotes = { ["en-US"] = "Changes", ["zh-CN"] = "- **搜索** 更快。\n- 更多内容" }
        };
        Assert.Equal("搜索 更快。", UpdateNotesPreview.Create(manifest, "zh-CN"));
        Assert.Equal("Changes", UpdateNotesPreview.Create(manifest, "de-DE"));
        Assert.EndsWith("更多内容", manifest.GetLocalizedReleaseNotes("zh-CN"));
        Assert.Empty(UpdateNotesPreview.Create(new AppUpdateManifest(), "zh-CN"));
    }

    [Fact]
    public void ProgressHasFiniteWidthAndOnlyTheNotesBodyScrolls()
    {
        var xaml = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);
        var progress = Named("UpdateProgressBar");
        Assert.Equal("Stretch", (string?)progress.Attribute("HorizontalAlignment"));
        Assert.DoesNotContain(progress.Ancestors(), e => e.Name.LocalName is "SettingsCard" or "SettingsExpander" ||
            e.Name.LocalName == "StackPanel" && (string?)e.Attribute("Orientation") == "Horizontal");
        var notes = Named("UpdateNotesScroller");
        Assert.Equal("240", (string?)notes.Attribute("MaxHeight"));
        Assert.Equal("Disabled", (string?)notes.Attribute("HorizontalScrollMode"));
        Assert.Equal("Auto", (string?)notes.Attribute("VerticalScrollBarVisibility"));
        Assert.DoesNotContain(notes, Named("ToggleUpdateNotesButton").Ancestors());
        Assert.DoesNotContain(notes, progress.Ancestors());
    }
}

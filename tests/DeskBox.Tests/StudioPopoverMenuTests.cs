using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioPopoverMenuTests
{
    private static IReadOnlyList<StudioPopoverMenu.Entry> Entries(CustomWidgetManifest manifest,
        CustomWidgetEvaluationContext? context = null) =>
        StudioPopoverMenu.Build(manifest, context ?? new(), n => $"Window {n}", label => $"Open {label}");

    [Fact]
    public void UsesLocalizedTitleOrHeadingWithoutChangingTheTarget()
    {
        const string json = """
        {
          "schemaVersion":1,"id":"custom.palette","name":"Palette","root":"main",
          "popovers":{
            "mainSettings":{"title":"${$i18n.settings}","root":"panel"},
            "detailEditor":{"root":"details"}
          },
          "elements":{
            "main":{"type":"Button","text":"Options","popover":"mainSettings"},
            "panel":{"type":"Text","text":"Other heading"},
            "details":{"type":"Stack","children":["hidden","top","field"]},
            "hidden":{"type":"Text","text":"Hidden","when":"false"},
            "top":{"type":"Stack","children":["caption"]},
            "caption":{"type":"Text","style":"bodyStrong","text":"Edit details · ${state.selected}"},
            "field":{"type":"Input","bind":"state.selected","placeholder":"Name"}
          },
          "state":{"selected":"Private data"}
        }
        """;
        var manifest = CustomWidgetManifestParser.Parse(json).Manifest!;
        var context = new CustomWidgetEvaluationContext
        {
            I18n = new Dictionary<string, string> { ["settings"] = "界面设置" },
            State = new Dictionary<string, string> { ["selected"] = "Private data" }
        };
        var entries = Entries(manifest, context);
        Assert.Equal(["mainSettings","detailEditor"], entries.Select(item => item.Id).ToArray());
        Assert.Equal(["界面设置","Edit details"], entries.Select(item => item.MenuText).ToArray());
        Assert.Equal("Open Edit details", entries[1].ButtonText);
        Assert.Equal("Other heading", Entries(manifest)[0].Title);
    }

    [Fact]
    public void FallsBackToOpeningControlThenNumberAndIgnoresClosingActions()
    {
        var manifest = new CustomWidgetManifest
        {
            View = new() { Children = [
                new() { Type = "Button", Text = "Cancel", OnClick = [new("popover.close", PopoverId:"one")] },
                new() { Type = "Button", Text = "Choose a color", Popover = "one" },
                new() { Type = "IconButton", Tooltip = "Details", OnClick = [new("popover.toggle", PopoverId:"two")] }
            ] },
            Popovers = [
                new() { Id = "one", Title = "one" },
                new() { Id = "two", Title = "${missing" },
                new() { Id = "internalId", Children = [new() { Type = "Input", Title = "Password", Text = "Secret" }] },
                new() { Id = "other", Children = [new() { Type = "Text", Text = "${state.selected}" }] }
            ]
        };
        Assert.Equal(["Choose a color","Details","Window 3","Window 4"],
            Entries(manifest).Select(entry => entry.MenuText).ToArray());
    }

    [Fact]
    public void LongOrRepeatedNamesRemainDistinctAndPreserveEmoji()
    {
        string prefix = new string('a', 23) + "👨‍👧";
        var entries = Entries(new CustomWidgetManifest { Popovers = [
            new() { Id = "one", Title = prefix + "\nFirst" },
            new() { Id = "two", Title = prefix + " Second" },
            new() { Id = "three", Title = prefix + " Second" }
        ] });
        Assert.Equal(prefix + "…", entries[0].MenuText);
        Assert.Equal(prefix + " First", entries[0].Title);
        Assert.Equal(3, entries.Select(entry => entry.MenuText).Distinct().Count());
        Assert.Equal(3, entries.Select(entry => entry.ButtonText).Distinct().Count());
        Assert.Equal(3, entries.Select(entry => entry.Id).Distinct().Count());
    }
}

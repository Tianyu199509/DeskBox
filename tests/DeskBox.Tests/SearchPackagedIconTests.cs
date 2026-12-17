using System.Buffers.Binary;
using System.Xml.Linq;
using DeskBox.Helpers;

namespace DeskBox.Tests;

public class SearchPackagedIconTests
{
    [Theory]
    [InlineData(150, 51, 48)]
    [InlineData(150, 38, 38)]
    [InlineData(150, 49, 37)]
    [InlineData(300, 96, 94)]
    public void Fit_TrimsPaddedTileButKeepsOriginalArtwork(int canvas, int width, int height)
    {
        using var pixels = Tile(canvas, (canvas - width) / 2, (canvas - height) / 2, width, height);
        var png = Assert.IsType<byte[]>(IconHelper.TryFitSearchIcon(pixels));
        int size = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        Assert.InRange(size, Math.Max(width, height), (int)Math.Ceiling(Math.Max(width, height) * 1.13));
        Assert.True(IconPngEncoder.TryDecodePngHasVisiblePixels(png));
    }

    [Fact]
    public void SoftShadowDoesNotShrinkTheLogoOrAlterItsPixels()
    {
        using var pixels = Tile(150, 51, 51, 48, 48);
        pixels.BgraPixels[(75 * 150 + 42) * 4 + 3] = 1;
        pixels.BgraPixels[(75 * 150 + 107) * 4 + 3] = 1;
        var png = Assert.IsType<byte[]>(IconHelper.TryFitSearchIcon(pixels));
        Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), 50, 54);
        Assert.Equal(1, pixels.BgraPixels[(75 * 150 + 42) * 4 + 3]);
    }

    [Fact]
    public void Fit_RespectsArtworkAtTheEdgeAndNormalMargins()
    {
        using var edge = Tile(150, 0, 115, 53, 35);
        Assert.NotNull(IconHelper.TryFitSearchIcon(edge));
        using var regular = Tile(150, 15, 15, 120, 120);
        Assert.Null(IconHelper.TryFitSearchIcon(regular));
        using var wide = Tile(150, 1, 60, 148, 30);
        Assert.Null(IconHelper.TryFitSearchIcon(wide));
        using var empty = Tile(150, 0, 0, 0, 0);
        Assert.Null(IconHelper.TryFitSearchIcon(empty));
        using var tiny = Tile(32, 4, 4, 16, 16);
        Assert.Null(IconHelper.TryFitSearchIcon(tiny));
    }

    private static IconPngEncoder.IconPixelBuffer Tile(int canvas, int x, int y, int width, int height)
    {
        var buffer = new byte[canvas * canvas * 4];
        for (int row = y; row < y + height; row++)
        for (int col = x; col < x + width; col++)
        {
            int offset = (row * canvas + col) * 4;
            buffer[offset] = 128;
            buffer[offset + 3] = 255;
        }
        return new(canvas, canvas, buffer);
    }

    [Fact]
    public void PopupAndSettingsShareTheSameEditorAndNativeControls()
    {
        const string app = "src/DeskBox/";
        foreach (string page in new[] { "Controls/Search/SearchCategoryPanel.xaml", "Views/SettingsSections/SearchSettingsSection.xaml" })
        {
            var doc = XDocument.Load(TestPaths.FromRepository(app + page));
            var shared = Assert.Single(doc.Descendants(), x => x.Name.LocalName == "SearchCategoryEditor");
            if (page.StartsWith("Views/SettingsSections/", StringComparison.Ordinal))
                Assert.NotNull(shared.Attribute("OrderChanged"));
            else
                Assert.Equal("ScopeList", (string?)shared.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")));
        }
        string editor = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/Search/SearchCategoryEditor.xaml.cs"));
        Assert.Contains("new CheckBox", editor);
        Assert.Contains("SetCategoryTabShown", editor);
        Assert.Contains("SetCategorySearchEnabled", editor);
        Assert.Contains("MoveCategory", editor);
        // Popup runs in the resident process, where settings-only resources are filtered.
        foreach (string key in new[] { "Widget.Stack.MoveUp", "Widget.Stack.MoveDown",
            "Settings.Clipboard.TabLayout.Reset", "Settings.Search.CategoryLayout.Title" })
        {
            Assert.False(DeskBox.Services.LocalizationService.IsPureSettingsUiKey(key));
        }
        Assert.DoesNotContain("Settings.FileMenu.", editor, StringComparison.Ordinal);
    }

    [Fact]
    public void CategoryPreferences_KeepTheDetachedEditorActiveUntilDismissal()
    {
        var results = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.ResultsAndPreview.cs"));
        Assert.Contains("if (!IsCategoryWindowOpen && _isPopupInputActive)", results);
        var popup = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.xaml.cs"));
        Assert.Contains("_categoryWindow?.ClosePopover(restoreOwnerForeground: false)", popup);
        var categories = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.CategoryTabs.cs"));
        Assert.Contains("window.PopoverClosed += CategoryWindow_Closed", categories);
        Assert.Contains("window.PopoverClosed -= CategoryWindow_Closed", categories);
        Assert.Contains("initialFocusTarget: panel.Dismiss", categories);
    }
}

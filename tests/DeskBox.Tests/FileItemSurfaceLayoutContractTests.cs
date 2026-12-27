using System.Xml.Linq;
using DeskBox.Helpers;

namespace DeskBox.Tests;

public sealed class FileItemSurfaceLayoutContractTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void StaleFileSurfaceEvents_CannotRemoveALiveRowOrRegisterADetachedOne()
    {
        string text = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs"));
        int start = text.IndexOf("private void ItemSurface_Loaded(", StringComparison.Ordinal);
        int leave = text.IndexOf("private void ItemSurface_Unloaded(", StringComparison.Ordinal);
        int next = text.IndexOf("private void ItemSurface_VisualStateChanged(", StringComparison.Ordinal);
        Assert.True(0 <= start && start < leave && leave < next);

        string loaded = text[start..leave];
        string unloaded = text[leave..next];
        AssertBeforeMutation(loaded, "IsLoaded: false", "_itemSurfaces.Add(border)");
        AssertBeforeMutation(unloaded, "IsLoaded: true", "_itemSurfaces.Remove(border)");
        AssertBeforeMutation(unloaded, "IsLoaded: true", "RestoreStackAnimationElement(border)");
        AssertBeforeMutation(unloaded, "IsLoaded: true", "_folderDropTarget = null");

        static void AssertBeforeMutation(string body, string guard, string mutation)
        {
            int condition = body.IndexOf(guard, StringComparison.Ordinal);
            int stop = body.IndexOf("return;", StringComparison.Ordinal);
            int change = body.IndexOf(mutation, StringComparison.Ordinal);
            Assert.True(condition >= 0 && condition < stop && stop < change, mutation);
        }
    }

    [Fact]
    public void InteractionShell_RemainsEagerAndKeepsItsHitTestAndPointerContract()
    {
        XElement surface = LoadSurface().Root!;
        XElement border = surface.Element(Presentation + "Border")!;

        Assert.Equal("SurfaceBorder", (string?)border.Attribute(Xaml + "Name"));
        Assert.Equal("InteractiveSurface", (string?)border.Attribute("Tag"));
        Assert.Equal("Transparent", (string?)border.Attribute("Background"));
        Assert.Null(border.Attribute("DataContext"));
        Assert.Null(border.Attribute(Xaml + "Load"));
        Assert.Null(border.Attribute("Margin"));
        Assert.Null(border.Attribute("Padding"));
        Assert.Equal("Stretch", (string?)border.Attribute("HorizontalAlignment"));
        string codeBehind = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/FileItemSurface.xaml.cs"));
        Assert.Contains("ApplyLayoutMetrics()", codeBehind, StringComparison.Ordinal);

        foreach (string eventName in new[]
        {
            "Loaded", "Unloaded", "PointerEntered", "PointerExited",
            "PointerPressed", "PointerReleased", "PointerCaptureLost"
        })
        {
            Assert.Equal("SurfaceBorder_" + eventName, (string?)border.Attribute(eventName));
        }

        // The outer hit target survives independently of either presentation.
        Assert.Empty(border.Elements());
        Assert.Contains("SurfaceBorder.Child = root;", codeBehind);
        Assert.Contains("GetDataTemplateComponent(current.Root)?.Recycle()", codeBehind);
        Assert.Contains("bindings.ProcessBindings(this, 0, 0, out _)", codeBehind);
    }

    [Theory]
    [InlineData("IconItemLayoutTemplate", "IconItemNameText")]
    [InlineData("ListItemLayoutTemplate", "ListItemNameText")]
    public void Presentations_KeepFileIdentitySeparateFromSurfacePresentationBindings(
        string templateKey,
        string nameElement)
    {
        XElement template = GetTemplate(templateKey);
        Assert.Equal("controls:FileItemSurface", (string?)template.Attribute(Xaml + "DataType"));
        XElement layout = template.Elements().Single();
        Assert.Null(layout.Attribute("Visibility"));

        // File operations resolve WidgetItem through the inherited DataContext.
        // A presentation must never replace it with a layout wrapper or owner.
        Assert.DoesNotContain(layout.DescendantsAndSelf(), element => element.Attribute("DataContext") is not null);
        XElement image = layout.Descendants(Presentation + "Image").Single();
        Assert.Equal("{Binding DisplayIcon}", (string?)image.Attribute("Source"));
        Assert.Null(image.Attribute("Visibility"));
        XElement name = layout.Descendants(Presentation + "TextBlock").Single(element =>
            (string?)element.Attribute(Xaml + "Name") == nameElement);
        Assert.Equal("{Binding Name}", (string?)name.Attribute("Text"));
    }

    [Theory]
    [InlineData("IconItemLayoutTemplate")]
    [InlineData("ListItemLayoutTemplate")]
    public void Presentations_DoNotIntroduceInputHandlersAndKeepActivityBadgeNonInteractive(string templateKey)
    {
        XElement layout = GetTemplate(templateKey).Elements().Single();
        string[] inputAttributes =
        [
            "AllowDrop", "DragOver", "DragEnter", "DragLeave", "Drop", "DragStarting",
            "PointerPressed", "PointerReleased", "PointerMoved", "Tapped", "DoubleTapped"
        ];
        Assert.DoesNotContain(layout.DescendantsAndSelf().Attributes(), attribute =>
            inputAttributes.Contains(attribute.Name.LocalName, StringComparer.Ordinal));

        XElement badge = layout.Descendants(Presentation + "Border").Single(element =>
            (string?)element.Attribute("Visibility") == "{x:Bind ActivityBadgeVisibility, Mode=OneWay}");
        Assert.Equal("False", (string?)badge.Attribute("IsHitTestVisible"));
        Assert.Equal("{x:Bind IsActivityActive, Mode=OneWay}", (string?)badge.Attribute(Xaml + "Load"));
        XElement ring = badge.Element(Presentation + "ProgressRing")!;
        Assert.Equal("{x:Bind IsActivityActive, Mode=OneWay}", (string?)ring.Attribute("IsActive"));
    }

    private static XElement GetTemplate(string key) => LoadSurface()
        .Descendants(Presentation + "DataTemplate")
        .Single(element => (string?)element.Attribute(Xaml + "Key") == key);

    [Fact]
    public void UnusedListColumnsAreDeferredAndGeneratedBindingsCanBeReactivated()
    {
        XElement layout = GetTemplate("ListItemLayoutTemplate");
        foreach (string name in new[] { "DetailDate", "DetailType", "DetailSize", "ContentMetadata" })
        {
            var column = layout.Descendants(Presentation + "TextBlock")
                .Single(x => (string?)x.Attribute(Xaml + "Name") == name);
            Assert.Equal("{x:Bind LayoutContext.Show" + name + ", Mode=OneWay}",
                (string?)column.Attribute(Xaml + "Load"));
        }
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/FileItemSurface.xaml.cs"));
        Assert.Contains("if (!_presentationBound) BindPresentation(current.Root);", source);
        Assert.Contains("SuspendPresentation();", source[source.IndexOf("internal void PrepareForContainerDetach()", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void ColdStartArtworkIsSelfContainedAndVisible()
    {
        var fallback = FileIconArtwork.ReadPixels(null);
        var fingerprints = new HashSet<string>();
        foreach (var name in new[] { "document", "folder", "application", "picture" })
        {
            using var asset = typeof(FileIconArtwork).Assembly.GetManifestResourceStream(
                $"DeskBox.FilePlaceholders.{name}.bgra.gz");
            Assert.NotNull(asset);
            var pixels = FileIconArtwork.ReadPixels(asset);
            Assert.False(fallback.AsSpan().SequenceEqual(pixels));
            Assert.True(fingerprints.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels))));
            Assert.Equal(FileIconArtwork.Size * FileIconArtwork.Size * 4, pixels.Length);
            Assert.Equal(0, pixels[3]);
            Assert.Equal(255, pixels[pixels.Length / 2 + FileIconArtwork.Size * 2 + 3]);
            for (int i = 0; i < pixels.Length; i += 4)
                Assert.True(Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])) <= pixels[i + 3]);
        }
    }

    [Fact]
    public void AbsentCorruptOrPartialResourcesStillDrawAnOpaqueSheet()
    {
        var fallback = FileIconArtwork.ReadPixels(null);
        Assert.Equal(0, fallback[3]);
        Assert.Equal(255, fallback[fallback.Length / 2 + FileIconArtwork.Size * 2 + 3]);
        using var invalid = new MemoryStream("not a gzip stream"u8.ToArray());
        Assert.Equal(fallback, FileIconArtwork.ReadPixels(invalid));
        using var partial = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(partial, System.IO.Compression.CompressionMode.Compress, true))
            gzip.Write([255, 255, 255, 255]);
        partial.Position = 0;
        Assert.Equal(fallback, FileIconArtwork.ReadPixels(partial));
    }

    private static XDocument LoadSurface() => XDocument.Load(TestPaths.FromRepository(
        "src/DeskBox/Controls/FileItemSurface.xaml"));
}

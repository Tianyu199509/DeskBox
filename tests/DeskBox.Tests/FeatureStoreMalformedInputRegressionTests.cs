using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for malformed or degenerate local-store inputs: a store
/// must degrade to an empty/normalized state instead of throwing or resolving
/// onto a directory it does not own.
/// </summary>
public sealed class FeatureStoreMalformedInputRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public FeatureStoreMalformedInputRegressionTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.FeatureStoreMalformedInputTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void SanitizeWidgetId_DotOnlyIds_NeverSurviveSanitization(string widgetId)
    {
        string sanitized = TodoWidgetStore.SanitizeWidgetId(widgetId);

        Assert.False(string.IsNullOrWhiteSpace(sanitized));
        Assert.NotEqual(".", sanitized);
        Assert.NotEqual("..", sanitized);
        Assert.True(Guid.TryParseExact(sanitized, "N", out _));
    }

    [Fact]
    public async Task DeleteForWidgetAsync_DotDotId_DoesNotDeleteDirectoriesOutsideTheWidgetsRoot()
    {
        string dataRoot = Path.Combine(_tempRoot, "data");
        string widgetsRoot = Path.Combine(dataRoot, "widgets");
        // A ".." widget id used to resolve onto <data> itself, so the recursive
        // attachment cleanup landed on this sibling tree.
        string siblingAttachments = Path.Combine(dataRoot, "attachments");
        Directory.CreateDirectory(siblingAttachments);
        Directory.CreateDirectory(widgetsRoot);
        string sentinel = Path.Combine(siblingAttachments, "bucket", "keep.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        await File.WriteAllTextAsync(sentinel, "keep");

        await TodoWidgetStore.DeleteForWidgetAsync(widgetsRoot, "..");

        Assert.True(File.Exists(sentinel));
        Assert.True(Directory.Exists(widgetsRoot));
    }

    [Fact]
    public async Task ClipboardStore_LoadAsync_ToleratesNullFilePathsOnLegacyItems()
    {
        // "filePaths": null deserializes to null on a non-nullable property; the
        // legacy "files:" hash migration used to dereference it with .Count.
        string root = Path.Combine(_tempRoot, "clipboard");
        Directory.CreateDirectory(root);
        const string json = """{"version":1,"items":[{"id":"files-1","kind":"Files","contentHash":"files:abc","filePaths":null}]}""";
        await File.WriteAllTextAsync(Path.Combine(root, "clipboard.json"), json);

        var store = new ClipboardStore(root);
        ClipboardStoreDocument doc = await store.LoadAsync();

        ClipboardHistoryItem item = Assert.Single(doc.Items);
        Assert.Equal("files-1", item.Id);
        Assert.NotNull(item.FilePaths);
        Assert.Empty(item.FilePaths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}

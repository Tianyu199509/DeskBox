using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for the newer-schema guards of the per-widget local stores:
/// a document this build must not reinterpret is never replaced and never has its
/// media reclaimed, no matter which store instance performs the write.
/// </summary>
public sealed class FeatureStoreFutureSchemaGuardRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public FeatureStoreFutureSchemaGuardRegressionTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.FeatureStoreFutureSchemaGuardTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task TodoWidgetStore_SecondInstanceServedFromSnapshotCache_DoesNotOverwriteUnparseableFutureSchema()
    {
        string widgetsRoot = Path.Combine(_tempRoot, "data", "widgets");
        string storePath = Path.Combine(widgetsRoot, "todo-widget", "todo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        const string futureJson = """{"version":99,"items":"breaking-non-array-shape"}""";
        await File.WriteAllTextAsync(storePath, futureJson);

        // The todo widget's own long-lived store: cold read caches the empty placeholder.
        var widgetStore = new TodoWidgetStore(widgetsRoot, "todo-widget");
        TodoWidgetData widgetView = await widgetStore.LoadAsync();
        Assert.Equal(99, widgetView.Version);
        Assert.Empty(widgetView.Items);

        // Quick capture / search "attach to todo": a brand-new instance for the
        // same path, served from the static snapshot cache.
        var writerStore = new TodoWidgetStore(widgetsRoot, "todo-widget");
        TodoWidgetData writerView = await writerStore.LoadAsync();
        Assert.Empty(writerView.Items);
        writerView.Items.Add(new TodoItem { Text = "added while the widget shows an empty list" });
        await writerStore.SaveAsync(writerView);

        Assert.Equal(futureJson, await File.ReadAllTextAsync(storePath));
        Assert.True(File.Exists(storePath + ".future-v99.bak"));
    }

    [Fact]
    public async Task ClearDiskUnpinnedAsync_KeepsMediaOfUnparseableFutureSchemaStore()
    {
        // "id" is a number where a string is expected, so the document cannot be
        // deserialized at all and LoadAsync yields an empty placeholder.
        const string futureJson = """{"version":99,"items":[{"id":7,"isPinned":true}]}""";
        string root = Path.Combine(_tempRoot, "unparseable", "clipboard");
        string storePath = Path.Combine(root, "clipboard.json");
        string imagePath = Path.Combine(root, "images", "pinned-image.png");
        string payloadPath = Path.Combine(root, "payloads", "txt_pinned-payload.txt");
        await CreateClipboardFixtureAsync(root, futureJson, imagePath, payloadPath);

        int removed = await ClipboardStore.ClearDiskUnpinnedAsync(root);

        Assert.Equal(0, removed);
        Assert.Equal(futureJson, await File.ReadAllTextAsync(storePath));
        Assert.True(File.Exists(imagePath));
        Assert.True(File.Exists(payloadPath));
    }

    [Fact]
    public async Task ClearDiskUnpinnedAsync_KeepsMediaOfParseableFutureSchemaStore()
    {
        // Additive future schema: the document parses, but "posterFileName" is a
        // media reference this build does not know, so its file looks orphaned to
        // the five fields the reference set is built from.
        string futureJson =
            "{\"version\":" + (ClipboardStore.CurrentVersion + 1) +
            ",\"items\":[{\"id\":\"pinned-image\",\"kind\":\"Image\",\"isPinned\":true," +
            "\"imageFileName\":\"pin.png\",\"posterFileName\":\"future-ref.png\"}]}";
        string root = Path.Combine(_tempRoot, "parseable-future", "clipboard");
        string storePath = Path.Combine(root, "clipboard.json");
        string imagePath = Path.Combine(root, "images", "pin.png");
        string futureReferencedPath = Path.Combine(root, "images", "future-ref.png");
        byte[] originalBytes = await CreateClipboardFixtureAsync(root, futureJson, imagePath, futureReferencedPath);

        int removed = await ClipboardStore.ClearDiskUnpinnedAsync(root);

        Assert.Equal(0, removed);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(storePath));
        Assert.True(File.Exists(imagePath));
        Assert.True(File.Exists(futureReferencedPath));
    }

    [Fact]
    public async Task ClearDiskUnpinnedAsync_CurrentSchema_StillRemovesUnpinnedItemsAndTheirMedia()
    {
        const string currentJson = """{"version":1,"items":[{"id":"keep","kind":"Image","isPinned":true,"imageFileName":"keep.png"},{"id":"gone","kind":"Image","isPinned":false,"imageFileName":"gone.png"}]}""";
        string root = Path.Combine(_tempRoot, "current", "clipboard");
        string storePath = Path.Combine(root, "clipboard.json");
        string keepPath = Path.Combine(root, "images", "keep.png");
        string gonePath = Path.Combine(root, "images", "gone.png");
        await CreateClipboardFixtureAsync(root, currentJson, keepPath, gonePath);

        int removed = await ClipboardStore.ClearDiskUnpinnedAsync(root);

        Assert.Equal(1, removed);
        Assert.True(File.Exists(keepPath));
        Assert.False(File.Exists(gonePath));
        string saved = await File.ReadAllTextAsync(storePath);
        Assert.Contains("\"id\":\"keep\"", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\":\"gone\"", saved, StringComparison.Ordinal);
    }

    private static async Task<byte[]> CreateClipboardFixtureAsync(
        string root,
        string storeJson,
        params string[] mediaFiles)
    {
        Directory.CreateDirectory(root);
        string storePath = Path.Combine(root, "clipboard.json");
        await File.WriteAllTextAsync(storePath, storeJson);
        foreach (string mediaFile in mediaFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(mediaFile)!);
            await File.WriteAllTextAsync(mediaFile, "placeholder");
        }

        return await File.ReadAllBytesAsync(storePath);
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

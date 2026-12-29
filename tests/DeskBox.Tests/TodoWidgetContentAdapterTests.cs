using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Tests;

public sealed class TodoWidgetContentAdapterTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _widgetsDataRoot;

    public TodoWidgetContentAdapterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _widgetsDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "widgets")).FullName;
    }

    [Fact]
    public async Task QuickCaptureAndTodo_OptIntoReusableGroupContentLifecycle()
    {
        Assert.True(
            typeof(IWidgetGroupContentCacheable).IsAssignableFrom(
                typeof(QuickCaptureWidgetContentAdapter)));
        Assert.True(
            typeof(IWidgetGroupContentCacheable).IsAssignableFrom(
                typeof(TodoWidgetContentAdapter)));

        var config = CreateConfig("todo-reusable");
        var adapter = new TodoWidgetContentAdapter(config, CreateViewModel(config));
        var reusable = Assert.IsAssignableFrom<IWidgetGroupContentCacheable>(adapter);

        Assert.False(reusable.IsReadyForReuse);
        await adapter.InitializeAsync();
        Assert.True(reusable.IsReadyForReuse);

        adapter.Dispose();
        Assert.False(reusable.IsReadyForReuse);
        adapter.Dispose();
    }

    [Fact]
    public async Task InitializeAsync_LoadsTodoDataForCreatableTodoKind()
    {
        await CreateStore("todo-widget").SaveAsync(new TodoWidgetData
        {
            Items =
            [
                new TodoItem { Id = "first", Text = "first task", SortOrder = 0 },
                new TodoItem { Id = "second", Text = "second task", SortOrder = 1, IsCompleted = true }
            ]
        });
        var config = CreateConfig("todo-widget");
        var viewModel = CreateViewModel(config);
        var adapter = new TodoWidgetContentAdapter(config, viewModel);

        await adapter.InitializeAsync();

        Assert.Equal(config, adapter.Config);
        Assert.Equal("todo-widget", adapter.WidgetId);
        Assert.Equal(WidgetKind.Todo, adapter.WidgetKind);
        Assert.True(adapter.ViewModel.IsInitialized);
        Assert.Collection(
            adapter.ViewModel.Items,
            item => Assert.Equal("first task", item.Text),
            item =>
            {
                Assert.Equal("second task", item.Text);
                Assert.True(item.IsCompleted);
            });
        Assert.True(WidgetRegistry.Default.CanCreateWindow(WidgetKind.Todo));
    }

    [Fact]
    public async Task HibernatedDrop_NeverImportsANoteThroughItsPlainTextFallback()
    {
        var config = CreateConfig("todo-drop");
        using var adapter = new TodoWidgetContentAdapter(config, CreateViewModel(config));
        await adapter.InitializeAsync();
        var note = new QuickCaptureItem { Body = "Keep the note ID" };
        var package = new DataPackage();
        DeskBoxDragData.SetQuickCaptureDragItems(package, [note]);
        DeskBoxDragData.SetText(package, "Fallback text", DeskBoxDragData.SourceQuickCapture);
        var view = package.GetView();
        Assert.True(adapter.CanImportExternalDrop(view));
        Assert.True(await adapter.ImportExternalDropAsync(view));
        WidgetFeedbackRequest? offer = null;
        adapter.FeedbackRequested += (_, args) => offer = args.Request;
        Assert.False(await adapter.ImportExternalDropAsync(view));
        Assert.True(offer?.HasAction);
        Assert.Equal(note.Id, Assert.Single(adapter.ViewModel.Items).Item.ConvertedFromNoteId);

        // Supersede the drag session without waiting for the two-minute TTL.
        DeskBoxDragData.SetQuickCaptureDragItems(new DataPackage(), [new QuickCaptureItem { Body = "Other" }]);
        Assert.Null(DeskBoxDragData.TryGetQuickCaptureDragItems(view));
        Assert.False(adapter.CanImportExternalDrop(view));
        Assert.False(await adapter.ImportExternalDropAsync(view));
        Assert.Single(adapter.ViewModel.Items);
        Assert.False(adapter.HasMaterializedView);

        var external = new DataPackage();
        external.SetText("External text");
        Assert.True(adapter.CanImportExternalDrop(external.GetView()));
        Assert.True(await adapter.ImportExternalDropAsync(external.GetView()));
        Assert.Equal(2, adapter.ViewModel.Items.Count);
    }

    [Fact]
    public async Task RefreshAsync_ReloadsTodoData()
    {
        var config = CreateConfig("todo-widget");
        var store = CreateStore("todo-widget");
        var adapter = new TodoWidgetContentAdapter(config, CreateViewModel(config, store));

        await adapter.InitializeAsync();
        Assert.Empty(adapter.ViewModel.Items);

        await store.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "later", Text = "later task" }]
        });

        await adapter.RefreshAsync();

        Assert.Equal("later task", Assert.Single(adapter.ViewModel.Items).Text);
    }

    [Fact]
    public void Constructor_RejectsNonTodoConfig()
    {
        var config = new WidgetConfig
        {
            Id = "file-widget",
            WidgetKind = WidgetKind.File
        };

        Assert.Throws<ArgumentException>(() => new TodoWidgetContentAdapter(config, CreateStore("file-widget"), TestServices.CreateLocalizationService()));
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

    private TodoWidgetStore CreateStore(string widgetId)
    {
        return new TodoWidgetStore(_widgetsDataRoot, widgetId);
    }

    private static WidgetConfig CreateConfig(string widgetId)
    {
        return new WidgetConfig
        {
            Id = widgetId,
            Name = "Todo",
            WidgetKind = WidgetKind.Todo
        };
    }

    private TodoWidgetViewModel CreateViewModel(WidgetConfig config, TodoWidgetStore? store = null)
    {
        return new TodoWidgetViewModel(
            store ?? CreateStore(config.Id),
            TestServices.CreateLocalizationService(),
            config);
    }
}

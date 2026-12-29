using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class TodoWidgetStoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _widgetsDataRoot;

    public TodoWidgetStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _widgetsDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "widgets")).FullName;
    }

    [Fact]
    public async Task LoadAsync_ReturnsEmptyDataWhenStoreDoesNotExist()
    {
        var store = CreateStore("todo-widget");

        var data = await store.LoadAsync();

        Assert.Equal(4, data.Version);
        Assert.Empty(data.Items);
        Assert.EndsWith(Path.Combine("todo-widget", "todo.json"), store.StorePath);
    }

    [Fact]
    public async Task DeleteForWidgetAsync_RemovesStoreBackupAttachmentsAndEmptyDirectory()
    {
        var store = CreateStore("todo-widget");
        await store.SaveAsync(CreateData("item-1", "buy milk"));
        // Force a resilient backup next to the store file.
        string backupPath = ResilientJsonStore.GetBackupPath(store.StorePath);
        await File.WriteAllTextAsync(backupPath, "{}");
        Directory.CreateDirectory(store.AttachmentDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(store.AttachmentDirectory, "spec.pdf"),
            [1, 2, 3]);
        string widgetDirectory = Path.GetDirectoryName(store.StorePath)!;

        await TodoWidgetStore.DeleteForWidgetAsync(_widgetsDataRoot, "todo-widget");

        Assert.False(File.Exists(store.StorePath));
        Assert.False(File.Exists(backupPath));
        Assert.False(Directory.Exists(store.AttachmentDirectory));
        Assert.False(Directory.Exists(widgetDirectory));
    }

    [Fact]
    public async Task DeleteForWidgetAsync_IsIdempotentAndKeepsSiblingWidgetData()
    {
        var removed = CreateStore("todo-a");
        var sibling = CreateStore("todo-b");
        await removed.SaveAsync(CreateData("item-1", "removed"));
        await sibling.SaveAsync(CreateData("item-2", "kept"));
        Directory.CreateDirectory(sibling.AttachmentDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(sibling.AttachmentDirectory, "keep.pdf"),
            [4, 5, 6]);

        await TodoWidgetStore.DeleteForWidgetAsync(_widgetsDataRoot, "todo-a");
        await TodoWidgetStore.DeleteForWidgetAsync(_widgetsDataRoot, "todo-a");

        Assert.False(File.Exists(removed.StorePath));
        Assert.True(File.Exists(sibling.StorePath));
        Assert.True(File.Exists(Path.Combine(sibling.AttachmentDirectory, "keep.pdf")));
    }

    [Fact]
    public async Task SaveAsync_PersistsAndReloadsItems()
    {
        var store = CreateStore("todo-widget");
        var createdAt = DateTimeOffset.Parse("2026-06-30T00:00:00Z");
        var updatedAt = DateTimeOffset.Parse("2026-06-30T00:10:00Z");
        var dueDate = DateTimeOffset.Parse("2026-07-01T00:00:00Z");

        await store.SaveAsync(new TodoWidgetData
        {
            Items =
            [
                new TodoItem
                {
                    Id = "first",
                    Text = " first task ",
                    IsCompleted = true,
                    DueDate = dueDate,
                    SortOrder = 1,
                    CreatedAt = createdAt,
                    UpdatedAt = updatedAt
                },
                new TodoItem
                {
                    Id = "second",
                    Text = "second task",
                    SortOrder = 0,
                    CreatedAt = createdAt,
                    UpdatedAt = updatedAt
                }
            ]
        });

        var reloaded = await CreateStore("todo-widget").LoadAsync();

        Assert.Collection(
            reloaded.Items,
            item =>
            {
                Assert.Equal("second", item.Id);
                Assert.Equal("second task", item.Text);
                Assert.False(item.IsCompleted);
                Assert.Equal(0, item.SortOrder);
            },
            item =>
            {
                Assert.Equal("first", item.Id);
                Assert.Equal("first task", item.Text);
                Assert.True(item.IsCompleted);
                Assert.Equal(dueDate, item.DueDate);
                Assert.Equal(updatedAt, item.CompletedAt);
                Assert.Equal(1, item.SortOrder);
            });
    }

    [Fact]
    public async Task LoadAsync_ReturnsEmptyDataForInvalidJson()
    {
        var store = CreateStore("todo-widget");
        Directory.CreateDirectory(Path.GetDirectoryName(store.StorePath)!);
        await File.WriteAllTextAsync(store.StorePath, "{ invalid json");

        var data = await store.LoadAsync();

        Assert.Equal(4, data.Version);
        Assert.Empty(data.Items);
        Assert.False(File.Exists(store.StorePath));
        Assert.Single(Directory.EnumerateFiles(
            Path.GetDirectoryName(store.StorePath)!,
            "todo.json.corrupt-*"));
    }

    [Fact]
    public async Task SaveAsync_PreservesPreviousVersionAsBackup()
    {
        var store = CreateStore("todo-widget");
        await store.SaveAsync(CreateData("first", "First version"));

        await store.SaveAsync(CreateData("second", "Second version"));

        string backupPath = ResilientJsonStore.GetBackupPath(store.StorePath);
        Assert.True(File.Exists(backupPath));
        using JsonDocument backup = JsonDocument.Parse(await File.ReadAllTextAsync(backupPath));
        JsonElement item = Assert.Single(backup.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("first", item.GetProperty("id").GetString());
    }

    [Fact]
    public async Task LoadAsync_QuarantinesCorruptPrimaryAndRecoversBackup()
    {
        var store = CreateStore("todo-widget");
        await store.SaveAsync(CreateData("recover", "Recover this version"));
        await store.SaveAsync(CreateData("latest", "Latest version"));
        await File.WriteAllTextAsync(store.StorePath, "{ invalid json");

        TodoWidgetData recovered = await store.LoadAsync();

        TodoItem item = Assert.Single(recovered.Items);
        Assert.Equal("recover", item.Id);
        Assert.True(File.Exists(store.StorePath));
        Assert.Single(Directory.EnumerateFiles(
            Path.GetDirectoryName(store.StorePath)!,
            "todo.json.corrupt-*"));
    }

    [Fact]
    public async Task SaveAsync_NormalizesItems()
    {
        var store = CreateStore("todo-widget");
        var now = DateTimeOffset.Parse("2026-06-30T00:00:00Z");

        await store.SaveAsync(new TodoWidgetData
        {
            Version = 0,
            Items =
            [
                new TodoItem
                {
                    Id = "duplicate",
                    Text = " keep ",
                    ColorMarker = "RED",
                    SortOrder = -5,
                    CreatedAt = now
                },
                new TodoItem
                {
                    Id = "duplicate",
                    Text = "remove duplicate",
                    SortOrder = 1,
                    CreatedAt = now
                },
                new TodoItem
                {
                    Id = "empty",
                    Text = "   ",
                    SortOrder = 2
                },
                new TodoItem
                {
                    Id = "",
                    Text = "new id",
                    ColorMarker = "blue",
                    SortOrder = 5
                }
            ]
        });

        var data = await store.LoadAsync();

        Assert.Equal(4, data.Version);
        Assert.Equal(2, data.Items.Count);
        Assert.Equal("duplicate", data.Items[0].Id);
        Assert.Equal("keep", data.Items[0].Text);
        Assert.Equal(TodoItem.RedColorMarker, data.Items[0].ColorMarker);
        Assert.Equal(0, data.Items[0].SortOrder);
        Assert.False(string.IsNullOrWhiteSpace(data.Items[1].Id));
        Assert.Equal("new id", data.Items[1].Text);
        Assert.Equal(TodoItem.BlueColorMarker, data.Items[1].ColorMarker);
        Assert.Null(data.Items[1].CompletedAt);
        Assert.Equal(1, data.Items[1].SortOrder);
        Assert.NotEqual(default, data.Items[1].CreatedAt);
        Assert.NotEqual(default, data.Items[1].UpdatedAt);
    }

    [Fact]
    public async Task StoresAreIsolatedPerWidget()
    {
        await CreateStore("first").SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "first-item", Text = "first" }]
        });
        await CreateStore("second").SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "second-item", Text = "second" }]
        });

        var first = await CreateStore("first").LoadAsync();
        var second = await CreateStore("second").LoadAsync();

        Assert.Equal("first-item", Assert.Single(first.Items).Id);
        Assert.Equal("second-item", Assert.Single(second.Items).Id);
    }

    [Fact]
    public async Task ClearAsync_RemovesAllItems()
    {
        var store = CreateStore("todo-widget");
        await store.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "item", Text = "task" }]
        });

        await store.ClearAsync();

        Assert.Empty((await store.LoadAsync()).Items);
    }

    [Fact]
    public async Task StorePath_SanitizesWidgetIdForDirectoryName()
    {
        var store = CreateStore("todo:widget?bad");
        await store.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Text = "task" }]
        });

        string? directoryName = Path.GetDirectoryName(store.StorePath);
        Assert.NotNull(directoryName);
        string widgetDirectoryName = Path.GetFileName(directoryName);
        Assert.DoesNotContain(':', widgetDirectoryName);
        Assert.DoesNotContain('?', widgetDirectoryName);
        Assert.True(File.Exists(store.StorePath));
    }

    [Fact]
    public async Task SavedJson_UsesCamelCase()
    {
        var store = CreateStore("todo-widget");

        await store.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "item", Text = "task" }]
        });

        string json = await File.ReadAllTextAsync(store.StorePath);
        using var document = JsonDocument.Parse(json);

        Assert.True(document.RootElement.TryGetProperty("version", out _));
        Assert.True(document.RootElement.TryGetProperty("items", out var items));
        Assert.True(items[0].TryGetProperty("isCompleted", out _));
        Assert.True(items[0].TryGetProperty("dueDate", out _));
        Assert.True(items[0].TryGetProperty("recurrence", out _));
        Assert.True(items[0].TryGetProperty("colorMarker", out _));
        Assert.False(document.RootElement.TryGetProperty("Version", out _));
    }

    [Fact]
    public async Task SaveAsync_NormalizesRecurrenceAndClearsInvalidGeneratedNextId()
    {
        var store = CreateStore("todo-widget");
        var dueDate = new DateTimeOffset(new DateTime(2026, 7, 10, 18, 30, 0, DateTimeKind.Local));

        await store.SaveAsync(new TodoWidgetData
        {
            Items =
            [
                new TodoItem
                {
                    Id = "recurring",
                    Text = "task",
                    DueDate = dueDate,
                    Recurrence = new TodoRecurrence
                    {
                        Mode = "DAILY",
                        AnchorDueDate = dueDate
                    },
                    GeneratedNextItemId = " should-clear "
                },
                new TodoItem
                {
                    Id = "completed-recurring",
                    Text = "completed task",
                    IsCompleted = true,
                    DueDate = dueDate,
                    Recurrence = new TodoRecurrence
                    {
                        Mode = TodoRecurrenceMode.Weekly
                    },
                    GeneratedNextItemId = "next-item"
                }
            ]
        });

        var data = await store.LoadAsync();
        var recurring = data.Items.Single(item => item.Id == "recurring");
        var completedRecurring = data.Items.Single(item => item.Id == "completed-recurring");

        Assert.Equal(TodoRecurrenceMode.Daily, recurring.Recurrence?.Mode);
        Assert.Equal(dueDate, recurring.Recurrence?.AnchorDueDate);
        Assert.Null(recurring.GeneratedNextItemId);
        Assert.Equal(TodoRecurrenceMode.Weekly, completedRecurring.Recurrence?.Mode);
        Assert.Equal(dueDate, completedRecurring.Recurrence?.AnchorDueDate);
        Assert.Equal("next-item", completedRecurring.GeneratedNextItemId);
    }

    [Fact]
    public async Task SaveAsync_AssignsSameRecurrenceSeriesIdAcrossGeneratedChain()
    {
        var store = CreateStore("todo-widget");
        var dueDate = new DateTimeOffset(new DateTime(2026, 7, 10, 10, 30, 0, DateTimeKind.Local));

        await store.SaveAsync(new TodoWidgetData
        {
            Items =
            [
                new TodoItem
                {
                    Id = "first",
                    Text = "task",
                    IsCompleted = true,
                    DueDate = dueDate,
                    Recurrence = new TodoRecurrence
                    {
                        Mode = TodoRecurrenceMode.Daily,
                        AnchorDueDate = dueDate
                    },
                    GeneratedNextItemId = "second"
                },
                new TodoItem
                {
                    Id = "second",
                    Text = "task",
                    DueDate = dueDate.AddDays(1),
                    Recurrence = new TodoRecurrence
                    {
                        Mode = TodoRecurrenceMode.Daily,
                        AnchorDueDate = dueDate
                    }
                }
            ]
        });

        var data = await store.LoadAsync();
        var first = data.Items.Single(item => item.Id == "first");
        var second = data.Items.Single(item => item.Id == "second");

        Assert.False(string.IsNullOrWhiteSpace(first.RecurrenceSeriesId));
        Assert.Equal(first.RecurrenceSeriesId, second.RecurrenceSeriesId);
    }

    [Fact]
    public async Task RecurrenceIndex_PreservesFirstKnownSeriesAcrossCyclesForksAndDisconnectedLists()
    {
        var store = CreateStore("todo-index");
        var due = DateTimeOffset.Now.AddDays(1);
        TodoItem Row(string id, string? next, string? series = null) => new()
        {
            Id = id, Text = "same", DueDate = due, IsCompleted = true, GeneratedNextItemId = next,
            RecurrenceSeriesId = series, Recurrence = new() { Mode = TodoRecurrenceMode.Daily, AnchorDueDate = due }
        };
        List<TodoItem> rows = [
            Row("root", "next"), Row("p1", "root", "other"), Row("p2", "root"),
            Row("next", "root", "chosen"), Row("disconnected", "missing", "standalone")
        ];
        for (int i = 0; i < 1200; i++)
            rows.Add(Row("item-" + i, i % 12 == 11 ? null : "item-" + (i + 1),
                i % 12 == 0 ? "series-" + (i / 12) : null));
        for (int i = 0; i < rows.Count; i++) rows[i].SortOrder = i;
        await store.SaveAsync(new TodoWidgetData { Items = rows });
        var saved = (await store.LoadAsync()).Items;
        Assert.Equal(rows.Count, saved.Count);
        Assert.All(saved.Take(4), item => Assert.Equal("chosen", item.RecurrenceSeriesId));
        Assert.Equal("standalone", saved[4].RecurrenceSeriesId);
        for (int i = 0; i < 1200; i++)
            Assert.Equal("series-" + (i / 12), saved[5 + i].RecurrenceSeriesId);
    }

    [Fact]
    public async Task SaveAsync_MigratesAndNormalizesDetailData()
    {
        var store = CreateStore("todo-widget");
        await store.SaveAsync(new TodoWidgetData
        {
            Version = 2,
            Items =
            [
                new TodoItem
                {
                    Id = "detail-item",
                    Text = "task",
                    Notes = "  useful note  ",
                    Steps =
                    [
                        new TodoStep { Id = "", Text = " second ", SortOrder = 8 },
                        new TodoStep { Text = "   ", SortOrder = 9 }
                    ],
                    Attachments =
                    [
                        new TodoAttachment
                        {
                            Id = "",
                            FilePath = " C:\\Temp\\spec.pdf ",
                            DisplayName = "",
                            Type = "pdf"
                        }
                    ]
                }
            ]
        });

        TodoWidgetData data = await store.LoadAsync();
        TodoItem item = Assert.Single(data.Items);

        Assert.Equal(4, data.Version);
        Assert.Equal("  useful note  ", item.Notes);
        TodoStep step = Assert.Single(item.Steps);
        Assert.False(string.IsNullOrWhiteSpace(step.Id));
        Assert.Equal("second", step.Text);
        Assert.Equal(0, step.SortOrder);
        TodoAttachment attachment = Assert.Single(item.Attachments);
        Assert.False(string.IsNullOrWhiteSpace(attachment.Id));
        Assert.Equal("spec.pdf", attachment.DisplayName);
        Assert.Equal("pdf", attachment.Type);
    }

    [Fact]
    public async Task LoadAsync_MigratesV3EndOfDayDueDatesToAllDayAndPreservesExplicitTimes()
    {
        var store = CreateStore("todo-v3-migration");
        Directory.CreateDirectory(Path.GetDirectoryName(store.StorePath)!);

        var legacyEndOfDay = new DateTimeOffset(new DateTime(2026, 7, 15, 23, 59, 0, DateTimeKind.Local));
        var explicitEvening = new DateTimeOffset(new DateTime(2026, 7, 15, 18, 30, 0, DateTimeKind.Local));
        string v3Json = JsonSerializer.Serialize(new
        {
            version = 3,
            items = new object[]
            {
                new
                {
                    id = "legacy-preset",
                    text = "Preset task",
                    isCompleted = false,
                    dueDate = legacyEndOfDay,
                    sortOrder = 0
                },
                new
                {
                    id = "explicit-time",
                    text = "Meeting",
                    isCompleted = false,
                    dueDate = explicitEvening,
                    sortOrder = 1
                }
            }
        });
        await File.WriteAllTextAsync(store.StorePath, v3Json);

        TodoWidgetData loaded = await store.LoadAsync();

        Assert.Equal(4, loaded.Version);
        TodoItem allDayItem = loaded.Items.Single(entry => entry.Id == "legacy-preset");
        Assert.False(allDayItem.HasDueTime);
        Assert.NotNull(allDayItem.DueDate);
        DateTimeOffset localAllDay = allDayItem.DueDate!.Value.ToLocalTime();
        Assert.Equal(new DateTime(2026, 7, 15, 0, 0, 0), localAllDay.DateTime);

        TodoItem timedItem = loaded.Items.Single(entry => entry.Id == "explicit-time");
        Assert.True(timedItem.HasDueTime);
        Assert.Equal(explicitEvening, timedItem.DueDate);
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

    private static TodoWidgetData CreateData(string id, string text)
    {
        return new TodoWidgetData
        {
            Items =
            [
                new TodoItem
                {
                    Id = id,
                    Text = text,
                    CreatedAt = DateTimeOffset.Parse("2026-07-01T00:00:00Z")
                }
            ]
        };
    }
}

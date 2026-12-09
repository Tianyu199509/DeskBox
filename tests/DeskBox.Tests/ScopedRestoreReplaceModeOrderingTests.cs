using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Ordering guarantees of the scoped cloud restore's overwrite (replace)
/// mode. The end state is snapshot-faithful — staged domain files land, live
/// domain files the snapshot lacks are deleted — but the two halves must run
/// copy-first: a copy that fails midway must not leave the live domain with
/// files already deleted and nothing copied in their place.
/// </summary>
public sealed class ScopedRestoreReplaceModeOrderingTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _appDataRoot;

    public ScopedRestoreReplaceModeOrderingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
    }

    [Fact]
    public async Task OverwriteMode_CopyFailure_KeepsEveryLiveStoreTheCopyNeverReached()
    {
        string dataDir = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDir, "settings.json"), "{}");

        // Live: one store the snapshot also carries (its file is replaced by
        // the sabotage below) and one that exists only on this device.
        var liveLocalOnly = new TodoWidgetStore(Path.Combine(dataDir, "widgets"), "z-local-only");
        await liveLocalOnly.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "z", Text = "local-z" }]
        });

        // Snapshot: a single todo store, whose destination is sabotaged so its
        // copy is the one that fails — the domain copy cannot complete.
        string sourceWidgets = Directory.CreateDirectory(
            Path.Combine(_tempRoot, "source-app-data", "data", "widgets")).FullName;
        await new TodoWidgetStore(sourceWidgets, "a-replaced").SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "a", Text = "cloud-a" }]
        });
        string backupPath = await new DeskBoxDataBackupService(Path.Combine(_tempRoot, "source-app-data"))
            .ExportScopedBackupAsync(Path.Combine(_tempRoot, "exports"), CloudBackupDomain.TodoData);

        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareScopedRestoreAsync(backupPath, CloudBackupDomain.TodoData);

        // Sabotage: a directory squatting on the store's destination makes
        // File.Copy fail with access denied.
        Directory.CreateDirectory(Path.Combine(dataDir, "widgets", "a-replaced", "todo.json"));

        Assert.True(await service.SetPendingRestoreItemReplaceModeAsync(true));
        DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(DeskBoxRestoreApplyKind.Scoped, result.Kind);
        // A retry stays pending: the marker survives the bounded-retry budget.
        Assert.True(File.Exists(service.PendingRestoreMarkerPath));

        // The only-local store must still hold the user's data. Delete-then-copy
        // had already removed it when the copy failed, and a restore abandoned
        // after its retry budget would have ended with that store gone.
        Assert.True(File.Exists(Path.Combine(dataDir, "widgets", "z-local-only", "todo.json")));
        TodoWidgetData localOnly = await new TodoWidgetStore(
            Path.Combine(dataDir, "widgets"), "z-local-only").LoadAsync();
        Assert.Equal("local-z", Assert.Single(localOnly.Items).Text);

        // Nothing outside the domain is touched: settings stay byte-identical.
        Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(dataDir, "settings.json")));
    }

    [Fact]
    public async Task OverwriteMode_LiveCasingDiffersFromArchive_KeepsTheRestoredStore()
    {
        // Windows keeps a directory's original casing when a file is copied
        // into it under a differently-cased spelling, so the leftover-deletion
        // pass must match restored paths ignoring case — a case-sensitive
        // comparison would delete the store it had just restored.
        string dataDir = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDir, "settings.json"), "{}");
        var liveUpper = new TodoWidgetStore(Path.Combine(dataDir, "widgets"), "A-Replaced");
        await liveUpper.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "a", Text = "local-a" }]
        });
        var liveLocalOnly = new TodoWidgetStore(Path.Combine(dataDir, "widgets"), "z-local-only");
        await liveLocalOnly.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "z", Text = "local-z" }]
        });

        string sourceWidgets = Directory.CreateDirectory(
            Path.Combine(_tempRoot, "source-app-data", "data", "widgets")).FullName;
        await new TodoWidgetStore(sourceWidgets, "a-replaced").SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "a", Text = "cloud-a" }]
        });
        string backupPath = await new DeskBoxDataBackupService(Path.Combine(_tempRoot, "source-app-data"))
            .ExportScopedBackupAsync(Path.Combine(_tempRoot, "exports"), CloudBackupDomain.TodoData);

        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareScopedRestoreAsync(backupPath, CloudBackupDomain.TodoData);
        Assert.True(await service.SetPendingRestoreItemReplaceModeAsync(true));
        DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();

        Assert.True(result.Succeeded, result.ErrorMessage);

        // Snapshot-faithful: the restored store survives in its on-disk casing,
        // the only-local store is gone.
        TodoWidgetData restored = await new TodoWidgetStore(
            Path.Combine(dataDir, "widgets"), "A-Replaced").LoadAsync();
        Assert.Equal("cloud-a", Assert.Single(restored.Items).Text);
        Assert.False(File.Exists(Path.Combine(dataDir, "widgets", "z-local-only", "todo.json")));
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Tests;

/// <summary>
/// Rollback of <see cref="DesktopShortcutAutoUpdateService.TryUpdateMatchingShortcutsAsync"/>
/// once the desktop source has already been deleted. From that point the staged
/// copy under the backup root is the only place the shortcut still exists, so
/// a later failure (manifest write, history commit) must put it back instead
/// of discarding the staging directory.
/// </summary>
public sealed class DesktopShortcutAutoUpdateRollbackTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CommitFailureAfterDesktopRemoval_RestoresDesktopShortcutAndClearsStaging()
    {
        (DesktopShortcutAutoUpdateService service, string widgetShortcut, string desktopShortcut, string backupRoot) =
            CreateScenario();

        Func<OrganizationHistoryEntry, Task> failingCommit = _ =>
            Task.FromException(new IOException("simulated history commit failure"));

        IOException thrown = Assert.IsType<IOException>(await Record.ExceptionAsync(() =>
            service.TryUpdateMatchingShortcutsAsync(
                desktopShortcut,
                DesktopOrganizationSourceScope.Personal,
                failingCommit)));

        Assert.Equal("simulated history commit failure", thrown.Message);

        // The desktop shortcut was deleted before the commit ran; its staged
        // copy must have been put back rather than deleted with the staging.
        Assert.True(File.Exists(desktopShortcut), "Deleted desktop shortcut must be restored on rollback.");
        Assert.Equal("new-v2", File.ReadAllText(desktopShortcut));
        Assert.Equal("old-v1", File.ReadAllText(widgetShortcut));
        AssertStagingCleared(backupRoot);
    }

    [Fact]
    public async Task CommitFailureWhenDesktopPathCannotBeRestored_KeepsStagedDesktopCopy()
    {
        (DesktopShortcutAutoUpdateService service, string widgetShortcut, string desktopShortcut, string backupRoot) =
            CreateScenario();

        // Something re-occupies the desktop path before the rollback runs, so
        // the staged copy cannot be put back in place.
        Func<OrganizationHistoryEntry, Task> reoccupyingCommit = _ =>
        {
            Directory.CreateDirectory(desktopShortcut);
            return Task.FromException(new IOException("simulated history commit failure"));
        };

        Assert.IsType<IOException>(await Record.ExceptionAsync(() =>
            service.TryUpdateMatchingShortcutsAsync(
                desktopShortcut,
                DesktopOrganizationSourceScope.Personal,
                reoccupyingCommit)));

        Assert.True(Directory.Exists(desktopShortcut), "The re-occupying entry must not be overwritten.");
        Assert.Equal("old-v1", File.ReadAllText(widgetShortcut));

        // Last remaining copy: the staging directory must survive.
        string[] stagedDirectories = Directory.GetDirectories(backupRoot);
        Assert.Single(stagedDirectories);
        string stagedDesktopCopy = Path.Combine(stagedDirectories[0], "desktop-source.lnk");
        Assert.True(File.Exists(stagedDesktopCopy), "Staged desktop copy must be kept when it cannot be restored.");
        Assert.Equal("new-v2", File.ReadAllText(stagedDesktopCopy));
    }

    [Fact]
    public async Task FailureBeforeDesktopRemoval_LeavesDesktopShortcutUntouchedAndClearsStaging()
    {
        (DesktopShortcutAutoUpdateService service, string widgetShortcut, string desktopShortcut, string backupRoot) =
            CreateScenario();

        // Deny read sharing on the desktop shortcut so the very first step
        // (staging its copy) fails, long before anything is replaced or deleted.
        using var heldDesktop = new FileStream(
            desktopShortcut,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        // The staging copy of the desktop shortcut cannot even be read, so the
        // update fails before anything is replaced or deleted.
        Assert.NotNull(await Record.ExceptionAsync(() =>
            service.TryUpdateMatchingShortcutsAsync(
                desktopShortcut,
                DesktopOrganizationSourceScope.Personal,
                _ => Task.CompletedTask)));

        Assert.True(File.Exists(desktopShortcut));
        Assert.Equal("old-v1", File.ReadAllText(widgetShortcut));
        AssertStagingCleared(backupRoot);
    }

    private (DesktopShortcutAutoUpdateService Service, string WidgetShortcut, string DesktopShortcut, string BackupRoot)
        CreateScenario()
    {
        string desktopDir = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "widget")).FullName;
        string backupRoot = Path.Combine(_root, "backups");

        var settingsService = new SettingsService(Path.Combine(_root, "settings"));
        settingsService.Settings.WidgetLayout.Widgets.Add(new WidgetConfig
        {
            Id = "rollback-widget",
            Name = "rollback",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetDir,
            FollowsDefaultStoragePath = true
        });

        string widgetShortcut = Path.Combine(widgetDir, "App.lnk");
        string desktopShortcut = Path.Combine(desktopDir, "App.lnk");
        File.WriteAllText(widgetShortcut, "old-v1");
        File.WriteAllText(desktopShortcut, "new-v2");

        const string targetExe = @"C:\Program Files\App\App.exe";
        var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [widgetShortcut] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [desktopShortcut] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true)
        };

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var service = new DesktopShortcutAutoUpdateService(
            settingsService,
            suppressions,
            backupRootDirectory: backupRoot,
            metadataReader: path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

        return (service, widgetShortcut, desktopShortcut, backupRoot);
    }

    private static void AssertStagingCleared(string backupRoot)
    {
        Assert.True(Directory.Exists(backupRoot));
        Assert.Empty(Directory.GetDirectories(backupRoot));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }
}

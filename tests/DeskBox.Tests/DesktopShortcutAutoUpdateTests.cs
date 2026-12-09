using System.Collections.Concurrent;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Tests;

public sealed class DesktopShortcutAutoUpdateTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void DefaultSettings_EnableShortcutAutoUpdateIndependentlyOfGeneralAutoOrganization()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.DesktopOrganization.DesktopShortcutAutoUpdateEnabled);
        Assert.False(defaults.DesktopOrganization.DesktopAutoOrganizationEnabled);
        Assert.Null(defaults.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc);

        DateTimeOffset baseline = new(2026, 11, 28, 8, 30, 0, TimeSpan.Zero);
        defaults.DesktopOrganization.DesktopShortcutAutoUpdateEnabled = false;
        defaults.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc = baseline;

        string json = JsonSerializer.Serialize(defaults, SettingsJsonContext.Default.AppSettings);
        AppSettings? reloaded = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);

        Assert.NotNull(reloaded);
        Assert.False(reloaded!.DesktopOrganization.DesktopShortcutAutoUpdateEnabled);
        Assert.Equal(baseline, reloaded.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc);
    }

    [Fact]
    public void FindMatchingWidgetShortcuts_MatchesExactTargetWhenRenamed_AndProtectsCustomArguments()
    {
        string desktopDir = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "widget-apps")).FullName;
        var settingsService = new SettingsService(Path.Combine(_root, "settings"));

        var widget = new WidgetConfig
        {
            Id = "apps-widget",
            Name = "常用软件",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetDir,
            FollowsDefaultStoragePath = true
        };
        settingsService.Settings.WidgetLayout.Widgets.Add(widget);

        string renamedWeChatInWidget = Path.Combine(widgetDir, "微信办公.lnk");
        string chromeProfileInWidget = Path.Combine(widgetDir, "Google Chrome - Work.lnk");
        File.WriteAllText(renamedWeChatInWidget, "old-wechat");
        File.WriteAllText(chromeProfileInWidget, "chrome-profile-1");

        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string wechatTarget64 = Path.Combine(pf64, @"Tencent\Weixin\Weixin.exe");
        string wechatTarget86 = string.IsNullOrWhiteSpace(pf86)
            ? wechatTarget64
            : Path.Combine(pf86, @"Tencent\Weixin\Weixin.exe");
        string chromeTarget = Path.Combine(pf64, @"Google\Chrome\Application\chrome.exe");

        string desktopWeChat = Path.Combine(desktopDir, "WeChat.lnk");
        string desktopBareChrome = Path.Combine(desktopDir, "Google Chrome.lnk");
        File.WriteAllText(desktopWeChat, "new-wechat");
        File.WriteAllText(desktopBareChrome, "new-bare-chrome");

        var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [renamedWeChatInWidget] = new(false, wechatTarget64, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [desktopWeChat] = new(false, wechatTarget86, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [chromeProfileInWidget] = new(false, chromeTarget, "--profile-directory=\"Profile 1\"", TargetIsDirectory: false, TargetExists: true),
            [desktopBareChrome] = new(false, chromeTarget, string.Empty, TargetIsDirectory: false, TargetExists: true)
        };

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var service = new DesktopShortcutAutoUpdateService(
            settingsService,
            suppressions,
            backupRootDirectory: Path.Combine(_root, "backups"),
            metadataReader: path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

        IReadOnlyList<MatchedWidgetShortcut> wechatMatches = service.FindMatchingWidgetShortcuts(
            desktopWeChat,
            settingsService.Settings.WidgetLayout.Widgets,
            new HashSet<string>(StringComparer.Ordinal));
        MatchedWidgetShortcut matchedWeChat = Assert.Single(wechatMatches);
        Assert.Equal(renamedWeChatInWidget, matchedWeChat.ShortcutPath, ignoreCase: true);
        Assert.Equal(ShortcutMatchTier.ExactTarget, matchedWeChat.MatchTier);

        IReadOnlyList<MatchedWidgetShortcut> chromeMatches = service.FindMatchingWidgetShortcuts(
            desktopBareChrome,
            settingsService.Settings.WidgetLayout.Widgets,
            new HashSet<string>(StringComparer.Ordinal));
        Assert.Empty(chromeMatches);
    }

    [Fact]
    public void FindMatchingWidgetShortcuts_Tier2MatchesVersionedInstallDirectory_AndRejectsUnrelatedSameStem()
    {
        string desktopDir = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "widget-dev")).FullName;
        var settingsService = new SettingsService(Path.Combine(_root, "settings"));

        var widget = new WidgetConfig
        {
            Id = "dev-widget",
            Name = "开发工具",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetDir,
            FollowsDefaultStoragePath = true
        };
        settingsService.Settings.WidgetLayout.Widgets.Add(widget);

        string oldCursorInWidget = Path.Combine(widgetDir, "Cursor.lnk");
        string genericLaunchInWidget = Path.Combine(widgetDir, "启动.lnk");
        File.WriteAllText(oldCursorInWidget, "cursor-0.45");
        File.WriteAllText(genericLaunchInWidget, "tool-a-launch");

        string newCursorOnDesktop = Path.Combine(desktopDir, "Cursor.lnk");
        string unrelatedGenericOnDesktop = Path.Combine(desktopDir, "启动.lnk");
        File.WriteAllText(newCursorOnDesktop, "cursor-0.46");
        File.WriteAllText(unrelatedGenericOnDesktop, "tool-b-launch");

        var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [oldCursorInWidget] = new(
                false,
                @"C:\Users\demo\AppData\Local\Programs\cursor\app-0.45.0\Cursor.exe",
                string.Empty,
                TargetIsDirectory: false,
                TargetExists: true),
            [newCursorOnDesktop] = new(
                false,
                @"C:\Users\demo\AppData\Local\Programs\cursor\app-0.46.1\Cursor.exe",
                string.Empty,
                TargetIsDirectory: false,
                TargetExists: true),
            [genericLaunchInWidget] = new(
                false,
                @"D:\Apps\VendorAlpha\run.exe",
                string.Empty,
                TargetIsDirectory: false,
                TargetExists: true),
            [unrelatedGenericOnDesktop] = new(
                false,
                @"D:\Apps\VendorBeta\run.exe",
                string.Empty,
                TargetIsDirectory: false,
                TargetExists: true)
        };

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var service = new DesktopShortcutAutoUpdateService(
            settingsService,
            suppressions,
            backupRootDirectory: Path.Combine(_root, "backups"),
            metadataReader: path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

        IReadOnlyList<MatchedWidgetShortcut> cursorMatches = service.FindMatchingWidgetShortcuts(
            newCursorOnDesktop,
            settingsService.Settings.WidgetLayout.Widgets,
            new HashSet<string>(StringComparer.Ordinal));
        MatchedWidgetShortcut cursorMatch = Assert.Single(cursorMatches);
        Assert.Equal(oldCursorInWidget, cursorMatch.ShortcutPath, ignoreCase: true);
        Assert.Equal(ShortcutMatchTier.VersionedTarget, cursorMatch.MatchTier);

        IReadOnlyList<MatchedWidgetShortcut> genericMatches = service.FindMatchingWidgetShortcuts(
            unrelatedGenericOnDesktop,
            settingsService.Settings.WidgetLayout.Widgets,
            new HashSet<string>(StringComparer.Ordinal));
        Assert.Empty(genericMatches);
    }

    [Fact]
    public async Task MultiWidgetCopies_AreUpdatedInPlaceWithoutDeletingSiblingCopies_AndUndoRestoresEverything()
    {
        string desktopDir = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        string widgetADir = Directory.CreateDirectory(Path.Combine(_root, "widget-a")).FullName;
        string widgetBDir = Directory.CreateDirectory(Path.Combine(_root, "widget-b")).FullName;
        string widgetBSubDir = Directory.CreateDirectory(Path.Combine(widgetBDir, "办公子目录")).FullName;

        var settingsService = new SettingsService(Path.Combine(_root, "settings"));
        settingsService.Settings.WidgetLayout.Widgets.Add(new WidgetConfig
        {
            Id = "widget-a",
            Name = "常用软件",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetADir,
            FollowsDefaultStoragePath = true
        });
        settingsService.Settings.WidgetLayout.Widgets.Add(new WidgetConfig
        {
            Id = "widget-b",
            Name = "办公工具",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetBDir,
            FollowsDefaultStoragePath = true
        });

        string copyA = Path.Combine(widgetADir, "Feishu.lnk");
        string copyB = Path.Combine(widgetBSubDir, "飞书自定义名称.lnk");
        string desktopResidual = Path.Combine(desktopDir, "Feishu.lnk");
        File.WriteAllText(copyA, "feishu-v1-copy-a");
        File.WriteAllText(copyB, "feishu-v1-copy-b");
        File.WriteAllText(desktopResidual, "feishu-v2-updated-from-installer");

        const string targetExe = @"C:\Users\demo\AppData\Local\Feishu\Feishu.exe";
        var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [copyA] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [copyB] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [desktopResidual] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true)
        };

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var organizer = TestOrganizerServices.Create(
            settingsService,
            new FileService(),
            () => desktopDir,
            recoveryJournalPath: Path.Combine(_root, "recovery.json"),
            desktopIconPositions: null,
            suppressionRegistry: suppressions,
            shortcutBackupRootPath: Path.Combine(_root, "shortcut-backups"),
            shortcutMetadataReader: path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

        DesktopShortcutAutoUpdateResult? result = await organizer.ShortcutAutoUpdate.TryUpdateMatchingShortcutsAsync(
            desktopResidual,
            DesktopOrganizationSourceScope.Personal,
            organizer.RecordShortcutAutoUpdateHistoryAsync);

        Assert.NotNull(result);
        Assert.Equal(2, result!.UpdatedShortcuts.Count);
        Assert.True(result.DesktopSourceRemoved);
        Assert.False(result.RequiresPublicDesktopCleanup);

        // Both user-placed widget copies remain in their respective widgets/subfolders
        // with preserved filenames and updated shortcut bytes; only desktop residual is removed.
        Assert.False(File.Exists(desktopResidual));
        Assert.True(File.Exists(copyA));
        Assert.True(File.Exists(copyB));
        Assert.Equal("feishu-v2-updated-from-installer", File.ReadAllText(copyA));
        Assert.Equal("feishu-v2-updated-from-installer", File.ReadAllText(copyB));

        await organizer.UndoAsync(result.History.Id);

        Assert.True(File.Exists(desktopResidual));
        Assert.Equal("feishu-v2-updated-from-installer", File.ReadAllText(desktopResidual));
        Assert.Equal("feishu-v1-copy-a", File.ReadAllText(copyA));
        Assert.Equal("feishu-v1-copy-b", File.ReadAllText(copyB));
        Assert.True(suppressions.TryConsume(desktopResidual));
    }

    [Fact]
    public async Task Watcher_StandaloneMode_UpdatesPersonalAndPublicShortcuts_IgnoresUnmatchedItems_AndSupportsUndo()
    {
        string personalDesktop = Directory.CreateDirectory(Path.Combine(_root, "personal-desktop")).FullName;
        string publicDesktop = Directory.CreateDirectory(Path.Combine(_root, "public-desktop")).FullName;
        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "apps-widget")).FullName;

        var settingsService = new SettingsService(Path.Combine(_root, "settings"));
        settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationEnabled = false;
        settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled = true;

        var widget = new WidgetConfig
        {
            Id = "apps-widget",
            Name = "应用",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetDir,
            FollowsDefaultStoragePath = true
        };
        settingsService.Settings.WidgetLayout.Widgets.Add(widget);

        string existingPersonalApp = Path.Combine(widgetDir, "Notion.url");
        string existingPublicApp = Path.Combine(widgetDir, "SteamGame.url");
        File.WriteAllText(
            existingPersonalApp,
            "[InternetShortcut]\r\nURL=https://www.notion.so/desktop\r\nIconIndex=0\r\n");
        File.WriteAllText(
            existingPublicApp,
            "[InternetShortcut]\r\nURL=steam://rungameid/570\r\nIconIndex=0\r\n");

        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var fileService = new FileService();
        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var organizer = TestOrganizerServices.Create(
            settingsService,
            fileService,
            () => personalDesktop,
            recoveryJournalPath: Path.Combine(_root, "recovery.json"),
            desktopIconPositions: null,
            suppressionRegistry: suppressions,
            shortcutBackupRootPath: Path.Combine(_root, "shortcut-backups"));
        var widgetManager = new WidgetManager(
            settingsService,
            fileService,
            organizer,
            new ThemeService(settingsService),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick-capture"))),
            () => personalDesktop,
            recycleManagedFolderDeletes: false);

        var notifications = new ConcurrentQueue<DesktopShortcutAutoUpdateCompleted>();
        using var watcher = new DesktopAutoOrganizationWatcher(
            settingsService,
            organizer,
            widgetManager,
            () => personalDesktop,
            () => clock.Now,
            static (_, cancellationToken) => Task.Delay(15, cancellationToken),
            isDesktopRenameActive: static () => false,
            publicDesktopPathProvider: () => publicDesktop);
        watcher.ShortcutAutoUpdated += notifications.Enqueue;
        watcher.Start();

        Assert.True(watcher.IsWatcherAllocatedForTesting);
        Assert.True(watcher.IsPublicWatcherAllocatedForTesting);

        // 1. Personal desktop residual shortcut update
        string personalResidual = Path.Combine(personalDesktop, "Notion.url");
        const string updatedNotionContent =
            "[InternetShortcut]\r\nURL=https://www.notion.so/desktop\r\nIconIndex=3\r\n";
        File.WriteAllText(personalResidual, updatedNotionContent);
        await Task.Delay(250);
        clock.Advance(TimeSpan.FromSeconds(20));

        await WaitUntilAsync(() => !File.Exists(personalResidual) && !notifications.IsEmpty);
        Assert.Equal(updatedNotionContent, File.ReadAllText(existingPersonalApp));
        Assert.True(notifications.TryDequeue(out DesktopShortcutAutoUpdateCompleted? personalNotice));
        Assert.Equal(DesktopOrganizationSourceScope.Personal, personalNotice!.SourceScope);
        Assert.True(personalNotice.DesktopSourceRemoved);

        // 2. Public desktop residual shortcut update
        string publicResidual = Path.Combine(publicDesktop, "Dota 2.url");
        const string updatedSteamContent =
            "[InternetShortcut]\r\nURL=steam://rungameid/570\r\nIconIndex=9\r\n";
        File.WriteAllText(publicResidual, updatedSteamContent);
        await Task.Delay(250);
        clock.Advance(TimeSpan.FromSeconds(20));

        await WaitUntilAsync(() => !File.Exists(publicResidual) && !notifications.IsEmpty);
        Assert.Equal(updatedSteamContent, File.ReadAllText(existingPublicApp));
        Assert.True(notifications.TryDequeue(out DesktopShortcutAutoUpdateCompleted? publicNotice));
        Assert.Equal(DesktopOrganizationSourceScope.Public, publicNotice!.SourceScope);
        Assert.True(publicNotice.DesktopSourceRemoved);

        // 3. Unmatched shortcut and regular file stay untouched when general auto-org is off
        string unmatchedShortcut = Path.Combine(personalDesktop, "UnorganizedBrandNew.url");
        string regularDoc = Path.Combine(personalDesktop, "report.txt");
        File.WriteAllText(
            unmatchedShortcut,
            "[InternetShortcut]\r\nURL=https://unmatched.example.com\r\n");
        File.WriteAllText(regularDoc, "keep on desktop");
        await Task.Delay(250);
        clock.Advance(TimeSpan.FromSeconds(25));
        await Task.Delay(250);
        Assert.True(File.Exists(unmatchedShortcut));
        Assert.True(File.Exists(regularDoc));
        Assert.True(notifications.IsEmpty);

        // 4. Undo from Toast notification restores widget shortcut + desktop shortcut without re-triggering
        await organizer.UndoAsync(personalNotice.HistoryId);
        Assert.True(File.Exists(personalResidual));
        Assert.Contains("IconIndex=0", File.ReadAllText(existingPersonalApp), StringComparison.Ordinal);

        await Task.Delay(250);
        clock.Advance(TimeSpan.FromSeconds(25));
        await Task.Delay(250);
        Assert.True(
            File.Exists(personalResidual),
            "Undone shortcut restored to desktop must be suppressed from immediate re-replacement.");
    }

    [Fact]
    public async Task PublicDesktopProtectedShortcut_UpdatesWidgetInPlaceWithoutFailing_AndFlagsUserCleanupAction()
    {
        string personalDesktop = Directory.CreateDirectory(Path.Combine(_root, "personal")).FullName;
        string publicDesktop = Directory.CreateDirectory(Path.Combine(_root, "public")).FullName;
        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "widget")).FullName;

        var settingsService = new SettingsService(Path.Combine(_root, "settings"));
        settingsService.Settings.WidgetLayout.Widgets.Add(new WidgetConfig
        {
            Id = "games-widget",
            Name = "游戏与工具",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = widgetDir,
            FollowsDefaultStoragePath = true
        });

        string widgetShortcut = Path.Combine(widgetDir, "ProtectedApp.lnk");
        string publicResidual = Path.Combine(publicDesktop, "ProtectedApp.lnk");
        File.WriteAllText(widgetShortcut, "old-protected-v1");
        File.WriteAllText(publicResidual, "new-protected-v2");
        // ReadOnly causes File.Delete to throw UnauthorizedAccessException on Windows,
        // deterministically exercising the non-elevated Public Desktop ACL fallback.
        File.SetAttributes(publicResidual, FileAttributes.ReadOnly);

        const string targetExe = @"C:\Program Files\ProtectedApp\App.exe";
        var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [widgetShortcut] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true),
            [publicResidual] = new(false, targetExe, string.Empty, TargetIsDirectory: false, TargetExists: true)
        };

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "suppressions.json"));
        var organizer = TestOrganizerServices.Create(
            settingsService,
            new FileService(),
            () => personalDesktop,
            recoveryJournalPath: Path.Combine(_root, "recovery.json"),
            desktopIconPositions: null,
            suppressionRegistry: suppressions,
            shortcutBackupRootPath: Path.Combine(_root, "shortcut-backups"),
            shortcutMetadataReader: path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

        try
        {
            DesktopShortcutAutoUpdateResult? result = await organizer.ShortcutAutoUpdate.TryUpdateMatchingShortcutsAsync(
                publicResidual,
                DesktopOrganizationSourceScope.Public,
                organizer.RecordShortcutAutoUpdateHistoryAsync);

            Assert.NotNull(result);
            Assert.Equal("new-protected-v2", File.ReadAllText(widgetShortcut));
            Assert.True(File.Exists(publicResidual));
            Assert.False(result!.DesktopSourceRemoved);
            Assert.True(result.RequiresPublicDesktopCleanup);
            Assert.True(
                suppressions.TryConsume(publicResidual),
                "Unremoved protected Public Desktop shortcut must be suppressed so the watcher does not loop.");

            await organizer.UndoAsync(result.History.Id);
            Assert.Equal("old-protected-v1", File.ReadAllText(widgetShortcut));
        }
        finally
        {
            if (File.Exists(publicResidual))
            {
                File.SetAttributes(publicResidual, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public void StoreMsixVirtualizedAppDataWidget_IsSkippedByShortcutAutoUpdate()
    {
        string desktopDir = Directory.CreateDirectory(Path.Combine(_root, "desktop-store")).FullName;
        string realAppDataSubdir = Directory.CreateDirectory(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeskBoxTests_StoreVfs_" + Guid.NewGuid().ToString("N"))).FullName;
        string safeWidgetDir = Directory.CreateDirectory(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData",
                "LocalLow",
                "DeskBoxTests_StoreSafe_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string desktopShortcut = Path.Combine(desktopDir, "MyTool - Kısayol.lnk");
            string vfsWidgetShortcut = Path.Combine(realAppDataSubdir, "MyTool.lnk");
            string safeWidgetShortcut = Path.Combine(safeWidgetDir, "MyTool.lnk");
            File.WriteAllText(desktopShortcut, "new");
            File.WriteAllText(vfsWidgetShortcut, "old-vfs");
            File.WriteAllText(safeWidgetShortcut, "old-safe");

            const string oldExe = @"C:\Program Files\MyTool\1.0.0\MyTool.exe";
            const string newExe = @"C:\Program Files\MyTool\2.0.0\MyTool.exe";
            var metadataMap = new Dictionary<string, ShortcutMetadataSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                [desktopShortcut] = new(false, newExe, string.Empty, false, true),
                [vfsWidgetShortcut] = new(false, oldExe, string.Empty, false, false),
                [safeWidgetShortcut] = new(false, oldExe, string.Empty, false, false)
            };

            var settingsService = new SettingsService(Path.Combine(_root, "settings-store"));
            var service = new DesktopShortcutAutoUpdateService(
                settingsService,
                new DesktopAutoOrganizationSuppressionRegistry(),
                Path.Combine(_root, "backups-store"),
                path => metadataMap.GetValueOrDefault(Path.GetFullPath(path)));

            WidgetConfig[] widgets =
            [
                new WidgetConfig
                {
                    Id = "vfs-widget",
                    Name = "AppDataVfs",
                    WidgetKind = WidgetKind.File,
                    MappedFolderPath = realAppDataSubdir,
                    FollowsDefaultStoragePath = false
                },
                new WidgetConfig
                {
                    Id = "safe-widget",
                    Name = "SafeApps",
                    WidgetKind = WidgetKind.File,
                    MappedFolderPath = safeWidgetDir,
                    FollowsDefaultStoragePath = true
                }
            ];

            // Packaged Store mode skips VFS-virtualized %LOCALAPPDATA% widget while matching safe widget & Turkish suffix.
            IReadOnlyList<MatchedWidgetShortcut> storeMatches = service.FindMatchingWidgetShortcuts(
                desktopShortcut,
                widgets,
                new HashSet<string>(),
                isPackagedStoreOverride: true);
            Assert.Single(storeMatches);
            Assert.Equal("safe-widget", storeMatches[0].Widget.Id);
            Assert.Equal(ShortcutMatchTier.VersionedTarget, storeMatches[0].MatchTier);

            // Direct mode allows both.
            IReadOnlyList<MatchedWidgetShortcut> directMatches = service.FindMatchingWidgetShortcuts(
                desktopShortcut,
                widgets,
                new HashSet<string>(),
                isPackagedStoreOverride: false);
            Assert.Equal(2, directMatches.Count);
        }
        finally
        {
            try
            {
                if (Directory.Exists(realAppDataSubdir))
                {
                    Directory.Delete(realAppDataSubdir, recursive: true);
                }
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(safeWidgetDir))
                {
                    Directory.Delete(safeWidgetDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void OutboundDragToDesktop_SuppressesShortcutArrivalsEvenWhenGeneralAutoOrgIsDisabled()
    {
        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(userDesktop) || !Directory.Exists(userDesktop))
        {
            return;
        }

        string widgetDir = Directory.CreateDirectory(Path.Combine(_root, "drag-out-widget")).FullName;
        string sourceShortcut = Path.Combine(widgetDir, "DeskBoxDragOutProbe_" + Guid.NewGuid().ToString("N") + ".lnk");
        File.WriteAllText(sourceShortcut, "probe");

        var settingsService = new SettingsService(Path.Combine(_root, "settings-drag"));
        settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationEnabled = false;
        settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled = true;

        var suppressions = new DesktopAutoOrganizationSuppressionRegistry(
            ledgerPath: Path.Combine(_root, "drag-suppressions.json"));
        var organizer = TestOrganizerServices.Create(
            settingsService,
            new FileService(),
            () => userDesktop,
            recoveryJournalPath: Path.Combine(_root, "drag-recovery.json"),
            desktopIconPositions: null,
            suppressionRegistry: suppressions);

        string expectedDesktopCopy = Path.Combine(userDesktop, Path.GetFileName(sourceShortcut));
        string expectedAltDragShortcut = Path.Combine(
            userDesktop,
            $"{Path.GetFileNameWithoutExtension(sourceShortcut)} - Shortcut.lnk");
        try
        {
            DeskBox.Helpers.DesktopOutboundDropCoordinator.SuppressDesktopArrivals(
                settingsService,
                organizer,
                [sourceShortcut],
                "unit-test");

            File.Copy(sourceShortcut, expectedDesktopCopy, overwrite: true);
            File.Copy(sourceShortcut, expectedAltDragShortcut, overwrite: true);

            Assert.True(suppressions.TryConsume(expectedDesktopCopy));
            Assert.True(suppressions.TryConsume(expectedAltDragShortcut));
        }
        finally
        {
            try { if (File.Exists(expectedDesktopCopy)) File.Delete(expectedDesktopCopy); } catch { }
            try { if (File.Exists(expectedAltDragShortcut)) File.Delete(expectedAltDragShortcut); } catch { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(condition(), "Expected condition was not met before the timeout.");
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

    private sealed class ManualClock(DateTimeOffset initial)
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = initial;

        public DateTimeOffset Now
        {
            get
            {
                lock (_gate)
                {
                    return _now;
                }
            }
        }

        public void Advance(TimeSpan delta)
        {
            lock (_gate)
            {
                _now += delta;
            }
        }
    }
}

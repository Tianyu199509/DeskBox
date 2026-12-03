using System.Security.AccessControl;
using System.Security.Principal;
using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class Feedback1443And1444RegressionTests
{
    [Fact]
    public void ShouldAllowShellOwnerWindow_RejectsDesktopOwnedNoActivateCloakedOrHiddenHandles()
    {
        const int WsExNoActivate = 0x08000000;

        Assert.True(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: true,
            isCloaked: false,
            extendedStyle: 0,
            ownedByDesktopIconLayer: false,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: false,
            isVisible: true,
            isCloaked: false,
            extendedStyle: 0,
            ownedByDesktopIconLayer: false,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: false,
            isCloaked: false,
            extendedStyle: 0,
            ownedByDesktopIconLayer: false,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: true,
            isCloaked: true,
            extendedStyle: 0,
            ownedByDesktopIconLayer: false,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: true,
            isCloaked: false,
            extendedStyle: WsExNoActivate,
            ownedByDesktopIconLayer: false,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: true,
            isCloaked: false,
            extendedStyle: 0,
            ownedByDesktopIconLayer: true,
            ownerParent: IntPtr.Zero));

        Assert.False(FileService.ShouldAllowShellOwnerWindow(
            isWindow: true,
            isVisible: true,
            isCloaked: false,
            extendedStyle: 0,
            ownedByDesktopIconLayer: false,
            ownerParent: new IntPtr(0x10234)));

        Assert.Equal(IntPtr.Zero, FileService.SanitizeShellOwnerWindow(IntPtr.Zero));
    }

    [Fact]
    public void CanBypassShellForInteractiveTransfer_AcceptsCleanWritableShortcutsAndRejectsShellRequiredCases()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"DeskBox1443-{Guid.NewGuid():N}");
        string sourceDir = Directory.CreateDirectory(Path.Combine(tempRoot, "desktop")).FullName;
        string destDir = Directory.CreateDirectory(Path.Combine(tempRoot, "widget")).FullName;
        try
        {
            string shortcutA = Path.Combine(sourceDir, "Steam.lnk");
            string shortcutB = Path.Combine(sourceDir, "App.url");
            File.WriteAllText(shortcutA, "fake-lnk-payload");
            File.WriteAllText(shortcutB, "[InternetShortcut]\r\nURL=https://example.com");

            var cleanPlans = new[]
            {
                new FileService.FileTransferPlan(shortcutA, Path.Combine(destDir, "Steam.lnk")),
                new FileService.FileTransferPlan(shortcutB, Path.Combine(destDir, "App.url"))
            };
            Assert.True(FileService.CanBypassShellForInteractiveTransfer(cleanPlans, move: true));
            Assert.True(FileService.CanBypassShellForInteractiveTransfer(cleanPlans, move: false));

            // 1. Existing destination file requires native conflict prompt.
            string conflictDest = Path.Combine(destDir, "Steam.lnk");
            File.WriteAllText(conflictDest, "already-there");
            Assert.False(FileService.CanBypassShellForInteractiveTransfer(cleanPlans, move: true));
            File.Delete(conflictDest);

            // 2. Intra-batch duplicate destination path requires conflict resolution.
            var duplicateDestPlans = new[]
            {
                new FileService.FileTransferPlan(shortcutA, Path.Combine(destDir, "Same.lnk")),
                new FileService.FileTransferPlan(shortcutB, Path.Combine(destDir, "Same.lnk"))
            };
            Assert.False(FileService.CanBypassShellForInteractiveTransfer(duplicateDestPlans, move: true));

            // 3. Directory transfers stay on Shell for nested lock/ACL handling.
            string subFolder = Directory.CreateDirectory(Path.Combine(sourceDir, "Docs")).FullName;
            var folderPlans = new[]
            {
                new FileService.FileTransferPlan(subFolder, Path.Combine(destDir, "Docs"))
            };
            Assert.False(FileService.CanBypassShellForInteractiveTransfer(folderPlans, move: true));

            // 4. Read-only source stays on Shell.
            File.SetAttributes(shortcutA, FileAttributes.ReadOnly);
            try
            {
                Assert.False(FileService.CanBypassShellForInteractiveTransfer(cleanPlans, move: true));
            }
            finally
            {
                File.SetAttributes(shortcutA, FileAttributes.Normal);
            }

            // 5. Locked source file (writer open without ShareDelete) stays on Shell for File-In-Use UI on move.
            using (var writerLock = new FileStream(shortcutA, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                Assert.False(FileService.CanBypassShellForInteractiveTransfer(cleanPlans, move: true));
            }

            // 6. Source in a directory lacking FILE_DELETE_CHILD + file lacking DELETE
            // (mirrors Public Desktop #138 under an unelevated token) stays on Shell for UAC.
            SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                string publicLikeDir = Directory.CreateDirectory(Path.Combine(tempRoot, "public-desktop")).FullName;
                string publicShortcut = Path.Combine(publicLikeDir, "SharedApp.lnk");
                File.WriteAllText(publicShortcut, "public-lnk");

                var dirInfo = new DirectoryInfo(publicLikeDir);
                var denyDirDeleteChild = new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.DeleteSubdirectoriesAndFiles,
                    AccessControlType.Deny);
                DirectorySecurity restrictedDirSecurity = dirInfo.GetAccessControl();
                restrictedDirSecurity.AddAccessRule(denyDirDeleteChild);
                dirInfo.SetAccessControl(restrictedDirSecurity);

                var fileInfo = new FileInfo(publicShortcut);
                var denyFileDelete = new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.Delete,
                    AccessControlType.Deny);
                FileSecurity restrictedFileSecurity = fileInfo.GetAccessControl();
                restrictedFileSecurity.AddAccessRule(denyFileDelete);
                fileInfo.SetAccessControl(restrictedFileSecurity);

                var publicPlans = new[]
                {
                    new FileService.FileTransferPlan(publicShortcut, Path.Combine(destDir, "SharedApp.lnk"))
                };
                try
                {
                    Assert.False(FileService.CanBypassShellForInteractiveTransfer(publicPlans, move: true));
                    // Plain copy only needs read access, so non-deletable source can still copy cleanly.
                    Assert.True(FileService.CanBypassShellForInteractiveTransfer(publicPlans, move: false));
                }
                finally
                {
                    FileSecurity restoreFileSecurity = fileInfo.GetAccessControl();
                    restoreFileSecurity.RemoveAccessRuleSpecific(denyFileDelete);
                    fileInfo.SetAccessControl(restoreFileSecurity);

                    DirectorySecurity restoreDirSecurity = dirInfo.GetAccessControl();
                    restoreDirSecurity.RemoveAccessRuleSpecific(denyDirDeleteChild);
                    dirInfo.SetAccessControl(restoreDirSecurity);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteTransferPlanAsync_InteractiveWindowFastPath_MovesShortcutDirectlyWithoutShellStall()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"DeskBox1443Move-{Guid.NewGuid():N}");
        string sourceDir = Directory.CreateDirectory(Path.Combine(tempRoot, "desktop")).FullName;
        string destDir = Directory.CreateDirectory(Path.Combine(tempRoot, "widget")).FullName;
        try
        {
            string sourceShortcut = Path.Combine(sourceDir, "Balatro.lnk");
            string destShortcut = Path.Combine(destDir, "Balatro.lnk");
            File.WriteAllText(sourceShortcut, "shortcut-bytes");

            var phases = new List<FileService.FileTransferPhase>();
            var service = new FileService();
            IReadOnlyList<FileService.FileTransferResult> results = await service.ExecuteTransferPlanAsync(
                [new FileService.FileTransferPlan(sourceShortcut, destShortcut)],
                move: true,
                useShellProgress: true,
                ownerWindowHandle: new IntPtr(0x1038E),
                progress: new SynchronousProgress(update => phases.Add(update.Phase)));

            FileService.FileTransferResult single = Assert.Single(results);
            Assert.Equal(sourceShortcut, single.SourcePath);
            Assert.Equal(destShortcut, single.DestinationPath);
            Assert.False(File.Exists(sourceShortcut));
            Assert.Equal("shortcut-bytes", File.ReadAllText(destShortcut));
            Assert.DoesNotContain(FileService.FileTransferPhase.DelegatedToShell, phases);
            Assert.Contains(FileService.FileTransferPhase.Completed, phases);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void IsCompactPlacementAttachedToExpanded_ValidatesAllCornersAndDetectsSameMonitorDetachment()
    {
        var expanded = new RectInt32(1041, 491, 439, 529);
        const double dpiScale = 1.25;

        // Attached at each of the 4 valid corner pivots:
        Assert.True(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041, 491, 310, 65), expanded, dpiScale)); // LeftTop
        Assert.True(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041 + 439 - 310, 491, 310, 65), expanded, dpiScale)); // RightTop
        Assert.True(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041, 491 + 529 - 65, 310, 65), expanded, dpiScale)); // LeftBottom
        Assert.True(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041 + 439 - 310, 491 + 529 - 65, 310, 65), expanded, dpiScale)); // RightBottom

        // Detached on the exact same 1920x1080 monitor (#1444 forensics coordinates):
        Assert.False(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041, 0, 878, 65), expanded, dpiScale));
        Assert.False(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1041, 0, 310, 65), new RectInt32(1486, 407, 434, 613), dpiScale));

        // Edge-clamped divergence where expanded clamped at x=1481 while capsule drifted to x=1540 or x=1600:
        Assert.False(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1540, 71, 310, 65), new RectInt32(1481, 71, 439, 414), dpiScale));
        Assert.False(WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
            new RectInt32(1600, 71, 310, 65), new RectInt32(1481, 71, 439, 414), dpiScale));
    }

    [Fact]
    public void ShouldUsePersistedExpandedBoundsOnRestore_CoversSmartPinnedOpenInFreeModeOnly()
    {
        Assert.True(WidgetCompactTransitionPolicy.ShouldUsePersistedExpandedBoundsOnRestore(
            isCompactBoundsStateActive: false,
            effectiveBehavior: WidgetCollapseBehavior.Smart,
            capsuleArrangementMode: "Free",
            hasArrangementSizeOverride: false,
            isSmartPinnedOpen: true));

        Assert.False(WidgetCompactTransitionPolicy.ShouldUsePersistedExpandedBoundsOnRestore(
            isCompactBoundsStateActive: false,
            effectiveBehavior: WidgetCollapseBehavior.Smart,
            capsuleArrangementMode: "Free",
            hasArrangementSizeOverride: false,
            isSmartPinnedOpen: false));

        Assert.False(WidgetCompactTransitionPolicy.ShouldUsePersistedExpandedBoundsOnRestore(
            isCompactBoundsStateActive: false,
            effectiveBehavior: WidgetCollapseBehavior.Smart,
            capsuleArrangementMode: "Bar",
            hasArrangementSizeOverride: false,
            isSmartPinnedOpen: true));
    }

    [Fact]
    public void CollapseWindow_WiresSameMonitorDetachedCompactHealingAcrossRestoreCaptureAndDrag()
    {
        string collapse = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Collapse.cs"));
        string healing = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.CompactHealing.cs"));

        Assert.Contains("HealDetachedCompactPlacementOnExpandedRestore(contentBounds, compact)", collapse, StringComparison.Ordinal);
        Assert.Contains("ResolveDraggedFreeCompactBounds(compactStart, expandedStart, clamped)", collapse, StringComparison.Ordinal);
        Assert.Contains("ShouldResetCompactPairBeforeInteraction(expanded, compact)", collapse, StringComparison.Ordinal);
        Assert.Contains("ReattachCompactBoundsToExpanded(clampedExpanded, scale)", healing, StringComparison.Ordinal);
        Assert.Contains("detachedOnSameDisplay", healing, StringComparison.Ordinal);
    }

    private sealed class SynchronousProgress(Action<FileService.FileTransferProgress> callback)
        : IProgress<FileService.FileTransferProgress>
    {
        public void Report(FileService.FileTransferProgress value) => callback(value);
    }
}

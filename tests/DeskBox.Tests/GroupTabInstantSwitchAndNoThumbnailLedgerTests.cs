using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class GroupTabInstantSwitchAndNoThumbnailLedgerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnscopedNegativeEntry_IsReprobedAfterUpgrade(int legacyVersion)
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-LedgerUpgrade-");
        try
        {
            string path = Path.Combine(dir.FullName, "ledger.bin");
            string file = Path.Combine(dir.FullName, "report.docx");
            var stamp = new FileThumbnailStamp(8, 123456, false);
            var old = new ShellNoThumbnailLedger(path, _ => (true, stamp));
            old.RecordNoThumbnail(file, stamp);
            old.FlushIfDirty();
            var data = File.ReadAllBytes(path);
            Assert.Equal(3, BitConverter.ToInt32(data, 4));
            BitConverter.GetBytes(legacyVersion).CopyTo(data, 4);
            File.WriteAllBytes(path, data);
            var upgraded = new ShellNoThumbnailLedger(path, _ => (true, stamp));
            Assert.False(upgraded.HasKnownNoThumbnail(file, stamp));
            upgraded.FlushIfDirty();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void NoThumbnailLedger_PersistsBinaryEntriesAndInvalidatesOnSizeTimeOrCloudHydrationChange()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"DeskBox-ledger-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string ledgerFile = Path.Combine(tempDir, "cache", "no-thumb-ledger.bin");
            string xlsxPath = Path.Combine(tempDir, "10月私聊解锁订单.xlsx");
            var currentStamp = new FileThumbnailStamp(
                FileSize: 28_672,
                LastWriteTimeUtcTicks: new DateTime(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc).Ticks,
                IsCloudUnhydrated: true);

            var ledger = new ShellNoThumbnailLedger(
                ledgerFile,
                _ => (true, currentStamp));

            Assert.False(ledger.HasKnownNoThumbnail(xlsxPath, currentStamp));
            ledger.RecordNoThumbnail(xlsxPath, currentStamp);
            Assert.True(ledger.HasKnownNoThumbnail(xlsxPath, currentStamp));
            Assert.True(ledger.HasKnownNoThumbnail(xlsxPath));

            // F7 hidden cache cleanup clears transient timeouts, NOT the deterministic ledger.
            ShellThumbnailProxy.ClearTransientFailures();
            Assert.True(ledger.HasKnownNoThumbnail(xlsxPath, currentStamp));

            // Flush to binary disk store and reload into a fresh ledger instance (simulating app/OS restart).
            ledger.FlushIfDirty();
            Assert.True(File.Exists(ledgerFile));

            var reloaded = new ShellNoThumbnailLedger(
                ledgerFile,
                _ => (true, currentStamp));
            Assert.Equal(1, reloaded.EntryCount);
            Assert.True(reloaded.HasKnownNoThumbnail(xlsxPath, currentStamp));

            // 1. OneDrive placeholder hydration (size and mtime unchanged, IsCloudUnhydrated flips true -> false)
            // must invalidate the negative entry so a newly downloaded file re-probes its real thumbnail.
            var hydratedStamp = currentStamp with { IsCloudUnhydrated = false };
            Assert.False(reloaded.HasKnownNoThumbnail(xlsxPath, hydratedStamp));
            Assert.Equal(0, reloaded.EntryCount);

            // Re-record hydrated local file without embedded thumbnail.
            currentStamp = hydratedStamp;
            reloaded.RecordNoThumbnail(xlsxPath, currentStamp);
            Assert.True(reloaded.HasKnownNoThumbnail(xlsxPath));

            // 2. Editing the file in Excel (size or mtime changed) auto-invalidates on disk probe.
            currentStamp = currentStamp with { FileSize = currentStamp.FileSize + 512 };
            Assert.False(reloaded.HasKnownNoThumbnail(xlsxPath));
            Assert.Equal(0, reloaded.EntryCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NoThumbnailLedger_SelfHealsCorruptOrTruncatedBinaryFileAndRejectsMediaOrUncPaths()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"DeskBox-ledger-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string ledgerFile = Path.Combine(tempDir, "no-thumb-ledger.bin");
            File.WriteAllBytes(ledgerFile, [0x01, 0x02, 0x03, 0x04, 0x05]);

            var stamp = new FileThumbnailStamp(1024, DateTime.UtcNow.Ticks, IsCloudUnhydrated: false);
            var ledger = new ShellNoThumbnailLedger(ledgerFile, _ => (true, stamp));

            // Corrupt file self-heals to empty instead of throwing.
            Assert.Equal(0, ledger.EntryCount);

            // Media files and UNC network shares must never be written into the persistent ledger.
            ledger.RecordNoThumbnail(@"C:\Photos\img01.jpg", stamp);
            ledger.RecordNoThumbnail(@"C:\Photos\clip.mp4", stamp);
            ledger.RecordNoThumbnail(@"\\nas\share\sheet.xlsx", stamp);
            Assert.Equal(0, ledger.EntryCount);

            // Valid local document records and flushes cleanly over the previously corrupt file.
            string docPath = Path.Combine(tempDir, "spec.rp");
            ledger.RecordNoThumbnail(docPath, stamp);
            ledger.FlushIfDirty();

            var cleanReload = new ShellNoThumbnailLedger(ledgerFile, _ => (true, stamp));
            Assert.Equal(1, cleanReload.EntryCount);
            Assert.True(cleanReload.HasKnownNoThumbnail(docPath, stamp));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NoThumbnailLedger_DiskStampCaptureReadsMetadataWithoutOpeningStream()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"DeskBox-ledger-stamp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "budget.xlsx");
            byte[] content = new byte[4096];
            File.WriteAllBytes(filePath, content);
            var info = new FileInfo(filePath);

            Assert.True(ShellNoThumbnailLedger.TryCaptureFileStampOnDisk(
                filePath,
                out FileThumbnailStamp diskStamp));
            Assert.True(diskStamp.IsValid);
            Assert.Equal(info.Length, diskStamp.FileSize);
            Assert.Equal(info.LastWriteTimeUtc.Ticks, diskStamp.LastWriteTimeUtcTicks);
            Assert.False(diskStamp.IsCloudUnhydrated);

            // Directories are rejected.
            Assert.False(ShellNoThumbnailLedger.TryCaptureFileStampOnDisk(tempDir, out _));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WarmIconPolicy_DistinguishesFinalAndProvisionalSharedExtensionIcons()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"DeskBox-warm-icon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stamp = new FileThumbnailStamp(8192, DateTime.UtcNow.Ticks, IsCloudUnhydrated: false);
            var ledger = new ShellNoThumbnailLedger(
                Path.Combine(tempDir, "ledger.bin"),
                _ => (true, stamp));

            // Shared extension candidates exclude folders, executables, shortcuts, and media (unless ShowImageFilesAsIcons).
            Assert.True(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\table.xlsx", isFolder: false, showImageFilesAsIcons: false));
            Assert.True(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\proto.rp", isFolder: false, showImageFilesAsIcons: false));
            Assert.False(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\Folder", isFolder: true, showImageFilesAsIcons: false));
            Assert.False(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\app.exe", isFolder: false, showImageFilesAsIcons: false));
            Assert.False(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\link.lnk", isFolder: false, showImageFilesAsIcons: false));
            Assert.False(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\site.url", isFolder: false, showImageFilesAsIcons: false));
            Assert.False(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\photo.png", isFolder: false, showImageFilesAsIcons: false));
            Assert.True(IconHelper.IsSharedExtensionIconCandidate(@"D:\Work\photo.png", isFolder: false, showImageFilesAsIcons: true));

            string xlsxPath = @"D:\Work\table.xlsx";
            string rpPath = @"D:\Work\proto.rp";

            // Extension with NO registered thumbnail provider (.rp) is immediately final.
            Assert.True(IconHelper.IsSharedExtensionWarmIconFinal(
                rpPath,
                stamp,
                showImageFilesAsIcons: false,
                ledgerOverride: ledger,
                registeredThumbnailProviderOverride: false));

            // Extension WITH a registered thumbnail provider (.xlsx) is provisional before probing,
            // so embedded-thumbnail documents (e.g. PDF/PPTX covers) still get upgraded asynchronously.
            Assert.False(IconHelper.IsSharedExtensionWarmIconFinal(
                xlsxPath,
                stamp,
                showImageFilesAsIcons: false,
                ledgerOverride: ledger,
                registeredThumbnailProviderOverride: true));

            // Once recorded in the no-thumbnail ledger for the matching stamp, .xlsx becomes immediately final!
            ledger.RecordNoThumbnail(xlsxPath, stamp);
            Assert.True(IconHelper.IsSharedExtensionWarmIconFinal(
                xlsxPath,
                stamp,
                showImageFilesAsIcons: false,
                ledgerOverride: ledger,
                registeredThumbnailProviderOverride: true));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GroupTwoTierResidency_KeepsAllGroupAdaptersAndScalesHotMaterializedViewsBySessionKind()
    {
        // Existing public contract remains intact:
        Assert.Equal(1, PerformanceSettingsPolicy.ResolveInactiveGroupContentCacheCapacity(PerformanceSettingsPolicy.CacheBudgetSmall));
        Assert.Equal(2, PerformanceSettingsPolicy.ResolveInactiveGroupContentCacheCapacity(PerformanceSettingsPolicy.CacheBudgetBalanced));
        Assert.Equal(3, PerformanceSettingsPolicy.ResolveInactiveGroupContentCacheCapacity(PerformanceSettingsPolicy.CacheBudgetLarge));

        // Tier-1 adapter residency keeps all inactive members of up to an 8-tab group warm (7 inactive + 1 active).
        Assert.Equal(
            WidgetGroupSettings.MaximumMemberCount - 1,
            PerformanceSettingsPolicy.ResolveInactiveGroupAdapterResidencyCapacity());

        // Tier-2 materialized XAML view slots keep 3-tab groups 100% hot even under Small on hardware desktops,
        // while capping software/RDP sessions at 1 off-screen visual tree.
        Assert.Equal(
            2,
            PerformanceSettingsPolicy.ResolveVisibleExpandedGroupMaterializedViewCapacity(
                PerformanceSettingsPolicy.CacheBudgetSmall,
                isSoftwareOrRemoteSession: false));
        Assert.Equal(
            3,
            PerformanceSettingsPolicy.ResolveVisibleExpandedGroupMaterializedViewCapacity(
                PerformanceSettingsPolicy.CacheBudgetBalanced,
                isSoftwareOrRemoteSession: false));
        Assert.Equal(
            4,
            PerformanceSettingsPolicy.ResolveVisibleExpandedGroupMaterializedViewCapacity(
                PerformanceSettingsPolicy.CacheBudgetLarge,
                isSoftwareOrRemoteSession: false));
        Assert.Equal(
            1,
            PerformanceSettingsPolicy.ResolveVisibleExpandedGroupMaterializedViewCapacity(
                PerformanceSettingsPolicy.CacheBudgetLarge,
                isSoftwareOrRemoteSession: true));
    }

    [Fact]
    public void ProxyBatchConcurrencyAndVisibleExpandedGroupMaintenance_RespectLongTermContracts()
    {
        string iconHelper = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Helpers/IconHelper.cs"));
        string memorySource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetManager.Memory.cs"));
        string switchingSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.ContentSwitching.cs"));

        // The proxy owns admission and batches. A second waiting queue in
        // front of it would let expired thumbnail work outlive the viewport.
        Assert.Contains("ShellThumbnailProxy.LoadThumbnailForDisplayAsync(", iconHelper, StringComparison.Ordinal);
        Assert.DoesNotContain("s_shellThumbnailProxySemaphore.WaitAsync()", iconHelper, StringComparison.Ordinal);

        // Visible expanded groups trim only beyond the hot view budget instead of tearing down
        // every inactive tab's XAML visual tree every 30s when KeepCapsuleContentWarm is false.
        Assert.Contains(
            "window.TrimDetachedInactiveGroupContentViewsForVisibleIdle()",
            memorySource,
            StringComparison.Ordinal);
        Assert.Contains(
            "!keepCapsuleWarm && !window.IsBoundsTransitionActive",
            memorySource,
            StringComparison.Ordinal);
        Assert.Contains(
            "TrimCachedGroupMaterializedViewsToCapacity(",
            switchingSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ReAuditHardening_ClearIconCacheInvalidatesLedgerAndHydrationPreservesProvisionalStampAndCanonicalPath()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"DeskBox-reaudit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string xlsxPath = Path.Combine(tempDir, "sheet.xlsx");
            File.WriteAllBytes(xlsxPath, new byte[2048]);
            Assert.True(ShellNoThumbnailLedger.TryCaptureFileStampOnDisk(xlsxPath, out FileThumbnailStamp stamp));

            ShellNoThumbnailLedger.Current.RecordNoThumbnail(xlsxPath, stamp);
            Assert.True(ShellNoThumbnailLedger.Current.HasKnownNoThumbnail(xlsxPath, stamp));

            // Even when resetTransientFailures is false (watcher metadata change path),
            // ClearIconCache(path) must invalidate the deterministic no-thumbnail ledger.
            IconHelper.ClearIconCache(xlsxPath, resetTransientFailures: false);
            Assert.False(ShellNoThumbnailLedger.Current.HasKnownNoThumbnail(xlsxPath, stamp));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        string hydrationSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WidgetViewModel.ItemHydration.cs"));
        string fileServiceSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/Shell/FileService.WarmIcons.cs"));

        // Symlink/junction canonical path parity between async hydration and warm synchronous lookup.
        Assert.Contains("!string.IsNullOrWhiteSpace(item.ResolvedIconPath)", fileServiceSource, StringComparison.Ordinal);
        Assert.Contains("item.ResolvedIconPath = result.ResolvedPath;", hydrationSource, StringComparison.Ordinal);

        // Provisional warm icons still stamp metadata so concurrent SyncFolderItems refreshes never blank-flash.
        Assert.Contains("RunOnHydrationCollectionThreadAsync(", hydrationSource, StringComparison.Ordinal);
        Assert.Contains("item.IsProvisionalIcon = !isFinal;", hydrationSource, StringComparison.Ordinal);
    }
}

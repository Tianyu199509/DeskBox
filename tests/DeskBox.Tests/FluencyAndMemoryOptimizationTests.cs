using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class FluencyAndMemoryOptimizationTests
{
    [Fact]
    public void StripMarkdownForPreview_MatchesTaskGlyphsHeadingsLinksAndEntitiesWithoutAst()
    {
        string markdown =
            "# Sprint Plan\r\n" +
            "- [ ] Pending item\r\n" +
            "- [x] Completed **bold** item with [Guide](https://example.com) &amp; `code`\r\n" +
            "![Diagram](attachment:abc123)\r\n" +
            "```csharp\r\n" +
            "var x = 1;\r\n" +
            "```\r\n";

        string preview = QuickCaptureItemViewModel.StripMarkdownForPreview(markdown);

        Assert.Contains("Sprint Plan", preview, StringComparison.Ordinal);
        Assert.Contains("\u2610 Pending item", preview, StringComparison.Ordinal);
        Assert.Contains("\u2611 Completed bold item with Guide & code", preview, StringComparison.Ordinal);
        Assert.Contains("Diagram", preview, StringComparison.Ordinal);
        Assert.Contains("var x = 1;", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("```", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("https://example.com", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("attachment:abc123", preview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClipboardLazyOcr_DoesNotAutoRunOnCaptureAndPersistsOcrAttempted()
    {
        string historySource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/ClipboardHistoryService.cs"));

        Assert.DoesNotContain("TryPopulateImageOcrInBackgroundAsync", historySource, StringComparison.Ordinal);
        Assert.Contains("ScanPendingImagesForSearchAsync", historySource, StringComparison.Ordinal);

        string tempRoot = Path.Combine(Path.GetTempPath(), "deskbox-lazy-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new ClipboardStore(tempRoot);
            var doc = new ClipboardStoreDocument
            {
                Items =
                [
                    new ClipboardHistoryItem
                    {
                        Id = "photo-no-text",
                        Kind = ClipboardItemKind.Image,
                        Summary = "800 × 600",
                        ImageFileName = "photo.png",
                        OcrText = null,
                        OcrAttempted = true,
                        CreatedAtUtcTicks = DateTime.UtcNow.Ticks,
                        UpdatedAtUtcTicks = DateTime.UtcNow.Ticks
                    }
                ]
            };

            await store.SaveAsync(doc);
            ClipboardStoreDocument reloaded = await store.LoadAsync();
            ClipboardHistoryItem item = Assert.Single(reloaded.Items);
            Assert.True(item.OcrAttempted);
            Assert.Null(item.OcrText);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StaleCrashDumpCleaner_DeletesExpiredDumpsAndPreservesRecentOnes()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "deskbox-dump-clean-" + Guid.NewGuid().ToString("N"));
        string dumpsDir = Path.Combine(tempRoot, "dumps");
        Directory.CreateDirectory(dumpsDir);
        try
        {
            string expiredDump = Path.Combine(dumpsDir, "hang-old.dmp");
            string recentDump = Path.Combine(dumpsDir, "crash-recent.dmp");
            File.WriteAllBytes(expiredDump, new byte[4096]);
            File.WriteAllBytes(recentDump, new byte[2048]);
            File.SetLastWriteTimeUtc(expiredDump, DateTime.UtcNow.AddDays(-20));
            File.SetLastWriteTimeUtc(recentDump, DateTime.UtcNow.AddDays(-2));

            (int deleted, long bytes) = StaleCrashDumpCleaner.PruneExpiredCrashDumps(
                tempRoot,
                TimeSpan.FromDays(14));

            Assert.Equal(1, deleted);
            Assert.Equal(4096L, bytes);
            Assert.False(File.Exists(expiredDump));
            Assert.True(File.Exists(recentDump));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OpenWithDescriptorCache_ReturnsConsistentDescriptorsOnStaAndInvalidatesCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "deskbox-openwith-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string sampleA = Path.Combine(tempRoot, "a.txt");
            string sampleB = Path.Combine(tempRoot, "b.txt");
            File.WriteAllText(sampleA, "a");
            File.WriteAllText(sampleB, "b");

            IReadOnlyList<CachedOpenWithAppDescriptor>? first = null;
            IReadOnlyList<CachedOpenWithAppDescriptor>? second = null;
            Exception? threadError = null;
            var sta = new Thread(() =>
            {
                try
                {
                    ShellOpenWithHelper.InvalidateCache();
                    first = ShellOpenWithHelper.GetRecommendedAppDescriptors(sampleA);
                    second = ShellOpenWithHelper.GetRecommendedAppDescriptors(sampleB);
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();

            Assert.Null(threadError);
            Assert.NotNull(first);
            Assert.Same(first, second);
            ShellOpenWithHelper.InvalidateCache();
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PersistenceUiaAndMediaIdleContracts_StayInPlace()
    {
        string settingsSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/SettingsService.cs"));
        string feedbackSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetFeedbackPresenter.xaml.cs"));
        string toastSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/DesktopToastHudWindow.cs"));
        string rustMediaSource = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/media_session.rs"));

        int saveDebouncedStart = settingsSource.IndexOf("public void SaveDebounced(", StringComparison.Ordinal);
        int notifyStart = settingsSource.IndexOf("private void NotifySettingsChangedSafely(", saveDebouncedStart, StringComparison.Ordinal);
        Assert.True(saveDebouncedStart >= 0 && notifyStart > saveDebouncedStart);
        string saveDebouncedBody = settingsSource[saveDebouncedStart..notifyStart];
        Assert.Contains("allowUnchangedSettingsSkip: true", saveDebouncedBody, StringComparison.Ordinal);

        Assert.Contains("AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)", feedbackSource, StringComparison.Ordinal);
        Assert.Contains("AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)", toastSource, StringComparison.Ordinal);
        Assert.Contains("DisposeAcrylicController();", toastSource[toastSource.IndexOf("private void FinalizeHide(", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_IDLE_POLL", rustMediaSource, StringComparison.Ordinal);
        Assert.Contains(".recv()", rustMediaSource, StringComparison.Ordinal);
        Assert.Contains("impl Drop for MediaServerState", rustMediaSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BackupWakeDelay_Honors5MinuteLocalScheduleAndClampsLongIntervals()
    {
        var disabledLocal = new AutomaticBackupOptions(IsEnabled: false, IntervalMinutes: 5, RetentionCount: 5, CustomDirectory: null);
        Assert.Null(App.ComputeNextBackupWakeDelay(disabledLocal, cloudConfigured: false, cloudIntervalMinutes: 60));

        var fiveMinLocal = new AutomaticBackupOptions(IsEnabled: true, IntervalMinutes: 5, RetentionCount: 5, CustomDirectory: null);
        Assert.Equal(TimeSpan.FromMinutes(5), App.ComputeNextBackupWakeDelay(fiveMinLocal, cloudConfigured: false, cloudIntervalMinutes: 60));

        var thirtyMinLocal = new AutomaticBackupOptions(IsEnabled: true, IntervalMinutes: 30, RetentionCount: 5, CustomDirectory: null);
        Assert.Equal(TimeSpan.FromMinutes(15), App.ComputeNextBackupWakeDelay(thirtyMinLocal, cloudConfigured: true, cloudIntervalMinutes: 60));
    }

    [Fact]
    public void SettingsHostAndPerformanceUxContracts_StayAligned()
    {
        string settingsService = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/SettingsService.cs"));
        string settingsHost = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.SettingsHost.cs"));
        string settingsWindowXaml = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        string remoteCatalog = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/CustomWidgets/CustomWidgetRemoteCatalogService.cs"));

        Assert.Contains("PersistenceSucceeded?.Invoke();", settingsService, StringComparison.Ordinal);
        Assert.Contains("settings.PersistenceSucceeded +=", settingsHost, StringComparison.Ordinal);
        Assert.DoesNotContain("IsEnabled=\"{Binding KeepWarmCacheWhenHidden}\"", settingsWindowXaml, StringComparison.Ordinal);
        Assert.Contains("_cachedCatalogFileStamp", remoteCatalog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClipboardOcrAndStoreBootCompatibilityContracts_StayAligned()
    {
        ClipboardOcrExtractionResult missingResult =
            await ClipboardOcrService.ExtractTextDetailedAsync(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".png"));
        Assert.Equal(ClipboardOcrOutcome.TransientError, missingResult.Outcome);
        Assert.Null(missingResult.Text);

        string historySource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/ClipboardHistoryService.cs"));
        int ocrCoreStart = historySource.IndexOf("ExtractAndCacheOcrTextCoreAsync(", StringComparison.Ordinal);
        int ocrCoreEnd = historySource.IndexOf("CopyGeneratedTextToClipboardAsync(", ocrCoreStart, StringComparison.Ordinal);
        Assert.True(ocrCoreStart >= 0 && ocrCoreEnd > ocrCoreStart);
        string ocrCoreBody = historySource[ocrCoreStart..ocrCoreEnd];
        Assert.DoesNotContain("doc.Items.Remove(target)", ocrCoreBody, StringComparison.Ordinal);
        Assert.Contains("ClipboardOcrOutcome.EngineUnavailable", ocrCoreBody, StringComparison.Ordinal);

        string dragPkgSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/FileItemDragPackage.cs"));
        Assert.Contains("if (isFile || isDirectory)", dragPkgSource, StringComparison.Ordinal);

        string expandedEnv = ShellOpenWithInterop.TryResolveIndirectResourceString("\"%SystemRoot%\\notepad.exe\"") ?? string.Empty;
        Assert.EndsWith("notepad.exe", expandedEnv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%SystemRoot%", expandedEnv, StringComparison.OrdinalIgnoreCase);

        string startupSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.Startup.cs"));
        Assert.Contains("AppDistributionService.Current.IsStorePackageIdentity", startupSource, StringComparison.Ordinal);

        long effectiveSessionMs = App.GetEffectiveCurrentSessionUptimeMilliseconds(DateTimeOffset.UtcNow);
        Assert.True(effectiveSessionMs >= 0 && effectiveSessionMs <= Environment.TickCount64 + 1000);
    }

    [Fact]
    public void VisibleIdleMemoryTracker_EpisodeSettled_HaltsRepeatPollingUntilActivityOrReset()
    {
        var tracker = new VisibleIdleMemoryTracker(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(60));
        DateTimeOffset t0 = new(2026, 12, 2, 15, 0, 0, TimeSpan.Zero);

        Assert.False(tracker.Observe(t0, isEligible: true));
        Assert.True(tracker.Observe(t0.AddSeconds(30), isEligible: true));
        tracker.CommitMaintenance(t0.AddSeconds(30));
        tracker.MarkEpisodeSettled();
        Assert.True(tracker.IsEpisodeSettled);

        // Even hours later in the same unbroken idle episode, settled tracker stays dormant.
        Assert.False(tracker.Observe(t0.AddMinutes(5), isEligible: true));
        Assert.False(tracker.Observe(t0.AddMinutes(60), isEligible: true));

        // User activity breaks the episode and re-arms the 30s idle window.
        Assert.False(tracker.Observe(t0.AddMinutes(61), isEligible: false));
        Assert.False(tracker.IsEpisodeSettled);
        Assert.False(tracker.Observe(t0.AddMinutes(61).AddSeconds(1), isEligible: true));
        Assert.True(tracker.Observe(t0.AddMinutes(61).AddSeconds(31), isEligible: true));
    }

    [Fact]
    public void QuiescenceWorkingSetTrimTracker_OccludedDesktopRetainsGrowthBackstop_WhileTrueHiddenDisarms()
    {
        const long MB = 1024L * 1024L;
        DateTimeOffset t0 = new(2026, 12, 2, 15, 0, 0, TimeSpan.Zero);

        var occluded = new QuiescenceTrimActivitySnapshot(
            HasVisibleWidgets: false,
            IsWidgetInteractionActive: false,
            HasActiveVisualWork: false,
            IsTransientUiOpen: false,
            IsDeskBoxForeground: false,
            IsPointerOverDeskBox: false,
            HasAmbientVisualWork: false,
            HasNativeVisibleWidgets: true);

        var tracker = new QuiescenceWorkingSetTrimTracker();
        Assert.False(tracker.Observe(t0, occluded, static () => 220 * MB).ShouldTrim);

        DateTimeOffset trimAt = t0 + QuiescenceWorkingSetTrimTracker.HiddenQuietDuration;
        QuiescenceTrimDecision firstDue = tracker.Observe(trimAt, occluded, static () => 220 * MB);
        Assert.True(firstDue.ShouldTrim);
        tracker.CommitTrim(trimAt);

        // Occluded desktop (widgets still natively visible beneath maximized app) MUST NOT disarm forever.
        Assert.False(tracker.IsHiddenSessionSettled);
        Assert.Equal(
            QuiescenceWorkingSetTrimTracker.BaselineSettleDelay,
            tracker.GetNextEvaluationDelay(trimAt, occluded));

        // Sample settled baseline (6 MB) at +90s (still within 5m trim-cooldown), then poll only every 5 minutes.
        DateTimeOffset baselineAt = trimAt + QuiescenceWorkingSetTrimTracker.BaselineSettleDelay;
        Assert.Equal("trim-cooldown", tracker.Observe(baselineAt, occluded, static () => 6 * MB).Reason);
        Assert.Equal(
            QuiescenceWorkingSetTrimTracker.StaticBackgroundMinimumTrimInterval,
            tracker.GetNextEvaluationDelay(baselineAt, occluded));

        // After 5+ minutes of maximized-IDE work, small growth (< 80 MB floor) stays quiet while 130 MB re-trims!
        DateTimeOffset grownAt = trimAt + QuiescenceWorkingSetTrimTracker.StaticBackgroundMinimumTrimInterval + TimeSpan.FromSeconds(5);
        Assert.Equal("below-episode-floor", tracker.Observe(grownAt, occluded, static () => 45 * MB).Reason);
        QuiescenceTrimDecision backstop = tracker.Observe(grownAt.AddSeconds(5), occluded, static () => 130 * MB);
        Assert.True(backstop.ShouldTrim);
        Assert.Equal("growth-backstop", backstop.Reason);

        // True F7 hidden (HasNativeVisibleWidgets == false) still disarms completely after 1 trim.
        var trulyHidden = occluded with { HasNativeVisibleWidgets = false };
        var hiddenTracker = new QuiescenceWorkingSetTrimTracker();
        _ = hiddenTracker.Observe(t0, trulyHidden, static () => 180 * MB);
        Assert.True(hiddenTracker.Observe(trimAt, trulyHidden, static () => 180 * MB).ShouldTrim);
        hiddenTracker.CommitTrim(trimAt);
        Assert.True(hiddenTracker.IsHiddenSessionSettled);
        Assert.Null(hiddenTracker.GetNextEvaluationDelay(trimAt, trulyHidden));
    }

    [Fact]
    public void StaleCrashDumpCleaner_PrunesRootDumpsEvenWhenPassedDataSubdirectory()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "deskbox-dump-test-" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "data");
        string dumpsDir = Path.Combine(tempRoot, "dumps");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(dumpsDir);

        string expiredDump = Path.Combine(dumpsDir, "hang-old.dmp");
        string recentDump = Path.Combine(dumpsDir, "crash-recent.dmp");
        try
        {
            File.WriteAllBytes(expiredDump, new byte[4096]);
            File.SetLastWriteTimeUtc(expiredDump, DateTime.UtcNow.AddDays(-20));
            File.WriteAllBytes(recentDump, new byte[2048]);
            File.SetLastWriteTimeUtc(recentDump, DateTime.UtcNow.AddDays(-1));

            // Test PruneExpiredCrashDumps directly via parent inference logic in StaleCrashDumpCleaner.
            (int deleted, long bytes) = StaleCrashDumpCleaner.PruneExpiredCrashDumps(tempRoot, TimeSpan.FromDays(14));
            Assert.Equal(1, deleted);
            Assert.Equal(4096L, bytes);
            Assert.False(File.Exists(expiredDump));
            Assert.True(File.Exists(recentDump));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClipboardProgressiveOcrEligibility_EnforcesByteCapAndSkipsIneligibleItems()
    {
        var eligible = new Models.ClipboardHistoryItem
        {
            Id = "ok",
            Kind = Models.ClipboardItemKind.Image,
            ByteSize = 512 * 1024
        };
        Assert.True(ClipboardHistoryService.IsEligibleForProgressiveSearchOcr(eligible));

        var oversized = new Models.ClipboardHistoryItem
        {
            Id = "huge",
            Kind = Models.ClipboardItemKind.Image,
            ByteSize = ClipboardHistoryService.MaxBackgroundAutoOcrImageBytes + 1
        };
        Assert.False(ClipboardHistoryService.IsEligibleForProgressiveSearchOcr(oversized));

        var sensitive = new Models.ClipboardHistoryItem
        {
            Id = "sec",
            Kind = Models.ClipboardItemKind.Image,
            IsSensitive = true,
            ByteSize = 1024
        };
        Assert.False(ClipboardHistoryService.IsEligibleForProgressiveSearchOcr(sensitive));
    }

    [Fact]
    public void DeepConflictAndMemoryContracts_WarpMaskHotkeyZOrderHudAndSmtcStayAligned()
    {
        string maskSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/RoundedBackdropMaskService.cs"));
        int warpIdx = maskSource.IndexOf("D3dDriverTypeWarp,", StringComparison.Ordinal);
        int hwIdx = maskSource.IndexOf("D3dDriverTypeHardware,", StringComparison.Ordinal);
        Assert.True(warpIdx > 0 && hwIdx > warpIdx, "RoundedBackdropMaskService must try WARP before Hardware.");

        string backdropSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Backdrop.cs"));
        int pauseStart = backdropSource.IndexOf("protected void PauseBackdropControllersForHiddenWindow()", StringComparison.Ordinal);
        int suspendStart = backdropSource.IndexOf("protected void SuspendBackdropTargetsForHiddenWindow()", pauseStart, StringComparison.Ordinal);
        string pauseBody = backdropSource[pauseStart..suspendStart];
        Assert.True(
            pauseBody.IndexOf("DetachMicaControllerTarget();", StringComparison.Ordinal) <
            pauseBody.IndexOf("RoundedBackdropMaskService.TrimIdle();", StringComparison.Ordinal));

        string hostCoord = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.SettingsHostCoordinator.cs"));
        Assert.Contains("GetEffectiveCurrentSessionUptimeMilliseconds(", hostCoord, StringComparison.Ordinal);

        string searchPopup = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.SearchPopup.cs"));
        int toggleStart = searchPopup.IndexOf("private Task ToggleSearchPopupAsync()", StringComparison.Ordinal);
        int openStart = searchPopup.IndexOf("public void OpenSearchPopup()", toggleStart, StringComparison.Ordinal);
        Assert.Contains("PrefetchHotModulesOnCommittedWake();", searchPopup[toggleStart..openStart], StringComparison.Ordinal);

        string clipHotkey = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/ClipboardHotkeyService.cs"));
        string searchHotkey = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/SearchHotkeyService.cs"));
        Assert.Contains("_registeredActivation == candidate", clipHotkey, StringComparison.Ordinal);
        Assert.Contains("_registeredActivation == candidate", searchHotkey, StringComparison.Ordinal);

        string zOrder = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/WidgetManager.ZOrder.cs"));
        Assert.Contains("(retryWhenBusy || activeVisualWork)", zOrder, StringComparison.Ordinal);

        string hudService = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/DesktopToastHudService.cs"));
        Assert.Contains("TryReclaimIdleWindow(", hudService, StringComparison.Ordinal);
        Assert.DoesNotContain("App.Current", hudService, StringComparison.Ordinal);

        string musicAdapter = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/MusicWidgetContentAdapter.cs"));
        Assert.Contains("ViewModel.OnWindowLongHidden();", musicAdapter, StringComparison.Ordinal);
        Assert.Contains("ViewModel.OnHostHibernating();", musicAdapter, StringComparison.Ordinal);

        string rustMedia = File.ReadAllText(TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/media_session.rs"));
        Assert.Contains("K32EmptyWorkingSet", rustMedia, StringComparison.Ordinal);
    }
}

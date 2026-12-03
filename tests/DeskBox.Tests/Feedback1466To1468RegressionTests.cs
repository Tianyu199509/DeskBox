using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml;

namespace DeskBox.Tests;

public sealed class Feedback1466To1468RegressionTests
{
    [Fact]
    public void ThumbnailProxyAndContextMenu_IsolateStdoutFlushLocalClipboardAndResolveStorePaths()
    {
        string rustMain = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/main.rs"));
        string rustMedia = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/media_session.rs"));
        string proxyCs = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Helpers/ShellContextMenuProxy.cs"));
        string selectionCs = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.SelectionAndMenus.cs"));

        Assert.Contains("isolate_protocol_stdout()", rustMain, StringComparison.Ordinal);
        Assert.Contains("PROTOCOL_STDOUT", rustMain, StringComparison.Ordinal);
        Assert.Contains("crate::windows_proxy::write_stdout", rustMedia, StringComparison.Ordinal);
        Assert.Contains("OleInitialize", rustMain, StringComparison.Ordinal);
        Assert.Contains("OleFlushClipboard", rustMain, StringComparison.Ordinal);
        Assert.Contains("current_thread_owns_clipboard", rustMain, StringComparison.Ordinal);
        Assert.Contains("is_safe_local_clipboard_flush_source", rustMain, StringComparison.Ordinal);
        Assert.Contains("MsgWaitForMultipleObjectsEx", rustMain, StringComparison.Ordinal);

        Assert.Contains("TaskCompletionSource<MenuResult>? Completion", proxyCs, StringComparison.Ordinal);
        Assert.Contains("internal static void Shutdown()", proxyCs, StringComparison.Ordinal);
        Assert.Contains("StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(", selectionCs, StringComparison.Ordinal);
    }

    [Fact]
    public void InputHooksAndWatchdog_WireDoubleSpaceSuppressSendInputFalsePositivesAndDeferForegroundQueries()
    {
        string doubleClick = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/DesktopDoubleClickActivationService.cs"));
        string reservedHook = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/ReservedHotkeyHookService.cs"));
        string watchdog = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/HookHealthWatchdog.cs"));
        string chordObserver = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Platform/ClipboardKeyboardChordObserver.cs"));
        string appSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/App.xaml.cs"));

        Assert.Contains("InputHookNativeBackend.TryGetModule", doubleClick, StringComparison.Ordinal);
        Assert.Contains("ReservedHotkeyMode.DoubleSpace =>", reservedHook, StringComparison.Ordinal);
        Assert.Contains("Win32Helper.IsFullscreenAppActive()", watchdog, StringComparison.Ordinal);
        Assert.Contains("_clipboardHistoryService?.RefreshChordObserverRegistration();", appSource, StringComparison.Ordinal);

        int hookCallbackStart = chordObserver.IndexOf("private unsafe IntPtr HookCallback", StringComparison.Ordinal);
        int queueCallIndex = chordObserver.IndexOf("ThreadPool.UnsafeQueueUserWorkItem", hookCallbackStart, StringComparison.Ordinal);
        int fgCallIndex = chordObserver.IndexOf("ClipboardPlatformInterop.GetForegroundWindow()", hookCallbackStart, StringComparison.Ordinal);
        Assert.True(hookCallbackStart >= 0 && queueCallIndex > hookCallbackStart && fgCallIndex > queueCallIndex);
    }

    [Fact]
    public void NativeInputHook_StartsQueriesAndStopsCleanly()
    {
        Assert.True(InputHookNativeBackend.TryGetModule(out ShortcutNativeModule? module));
        Assert.NotNull(module);

        using var notifyEvent = new AutoResetEvent(initialState: false);
        try
        {
            InputHookNativeCallResult started =
                module!.StartMouseLowLevelHook(notifyEvent.SafeWaitHandle.DangerousGetHandle());
            Assert.True(started.Success, $"{started.Failure}: {started.Detail}");
            Assert.True(started.IsActive);
            Assert.NotEqual(0u, started.ThreadId);

            Span<InputHookNativeMouseSample> samples = stackalloc InputHookNativeMouseSample[8];
            InputHookNativeCallResult queried = module.QueryAndDrainMouseLowLevelHook(samples);
            Assert.True(queried.Success, $"{queried.Failure}: {queried.Detail}");
            Assert.True(queried.IsActive);
        }
        finally
        {
            InputHookNativeCallResult stopped = module!.StopMouseLowLevelHook();
            Assert.True(stopped.Success, $"{stopped.Failure}: {stopped.Detail}");
            Assert.False(stopped.IsActive);
        }
    }

    [Fact]
    public async Task WidgetShellContentHost_RetainsWarmReusableContentOnCancelAndRollback_DisposesColdCandidate()
    {
        var retained = new List<IWidgetContent>();
        var host = new WidgetShellContentHost(
            setContent: _ => { },
            beginTransition: (_, _) => { },
            rollbackTransition: _ => { },
            retainContent: content =>
            {
                retained.Add(content);
                return true;
            });

        var active = new StubCacheableContent("active", isReadyForReuse: true);
        await host.SetContentAsync(active);
        retained.Clear();

        // 1. Pre-cancelled token retains warm reusable content without disposing it.
        var warmCancelled = new StubCacheableContent("warm-cancelled", isReadyForReuse: true);
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.PrepareContentAsync(warmCancelled, cancelledCts.Token));
        Assert.Equal(0, warmCancelled.DisposeCount);
        Assert.Contains(warmCancelled, retained);
        retained.Clear();

        // 2. Unconsumed prepared content disposal retains warm reusable content.
        var warmPrepared = new StubCacheableContent("warm-prepared", isReadyForReuse: true);
        using (WidgetShellContentHost.WidgetShellPreparedContent? prepared =
               await host.PrepareContentAsync(warmPrepared, CancellationToken.None))
        {
            Assert.NotNull(prepared);
        }

        Assert.Equal(0, warmPrepared.DisposeCount);
        Assert.Contains(warmPrepared, retained);
        retained.Clear();

        // 3. RollbackTransition retains warm reusable content.
        var warmRolledBack = new StubCacheableContent("warm-rollback", isReadyForReuse: true);
        using (WidgetShellContentHost.WidgetShellPreparedContent? prepared =
               await host.PrepareContentAsync(warmRolledBack, CancellationToken.None))
        using (WidgetShellContentHost.WidgetShellContentTransition? transition =
               host.CommitPreparedContent(prepared!))
        {
            transition!.Rollback();
        }

        Assert.Equal(0, warmRolledBack.DisposeCount);
        Assert.Contains(warmRolledBack, retained);
        retained.Clear();

        // 4. Cold uninitialized candidate (IsReadyForReuse == false) is still disposed.
        var coldCancelled = new StubCacheableContent("cold-cancelled", isReadyForReuse: false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.PrepareContentAsync(coldCancelled, cancelledCts.Token));
        Assert.Equal(1, coldCancelled.DisposeCount);
        Assert.Empty(retained);
    }

    [Fact]
    public void SettingsDragAndClipboardPeek_AvoidMidDropClearAndDisposedCtsCrash()
    {
        string searchSectionCs = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/SearchSettingsSection.xaml.cs"));
        string searchSectionXaml = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/SearchSettingsSection.xaml"));
        string searchPopupTabs = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.CategoryTabs.cs"));
        string clipboardContent = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/ClipboardWidgetContent.xaml.cs"));

        Assert.Contains("RefreshSearchCategoryMoveButtonsInPlace(", searchSectionCs, StringComparison.Ordinal);
        Assert.Contains("SvgImageSource UriSource=\"ms-appx:///Assets/WidgetTitleIcons/todo.svg\"", searchSectionXaml, StringComparison.Ordinal);
        Assert.Contains("SvgImageSource UriSource=\"ms-appx:///Assets/WidgetTitleIcons/quick-capture.svg\"", searchSectionXaml, StringComparison.Ordinal);
        Assert.Contains("RefreshManageTabsMoveButtonsInPlace()", searchPopupTabs, StringComparison.Ordinal);
        Assert.Contains("peekLoadCts.Cancel();\n            }\n            catch (ObjectDisposedException)", clipboardContent.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    private sealed class StubCacheableContent(string id, bool isReadyForReuse) :
        IWidgetContent,
        IWidgetGroupContentCacheable,
        IDisposable
    {
        public bool IsReadyForReuse => isReadyForReuse;

        public int DisposeCount { get; private set; }

        public WidgetConfig Config { get; } = new()
        {
            Id = id,
            Name = id,
            WidgetKind = WidgetKind.Todo
        };

        public string WidgetId => id;

        public WidgetKind WidgetKind => WidgetKind.Todo;

        public FrameworkElement View => throw new NotSupportedException();

        public Task InitializeAsync() => Task.CompletedTask;

        public Task RefreshAsync() => Task.CompletedTask;

        public void PrepareForReuse()
        {
        }

        public void ApplyAppearance()
        {
        }

        public void OnActivated()
        {
        }

        public void OnDeactivated()
        {
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }
}

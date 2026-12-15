using System.Runtime.CompilerServices;
using System.Text;
using DeskBox.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;
using static DeskBox.Platform.MonitorAndBackdropInterop;

namespace DeskBox.Helpers;

/// <summary>
/// Shared Win32 + XamlRoot keyboard/IME focus activation and transient focus-steal
/// classification (Windows Emoji Picker <c>Win + .</c>, out-of-process CJK IME candidate
/// windows, and WinUI <c>TextCommandBarFlyout</c> / <c>PopupWindowSiteBridge</c> menus).
/// </summary>
internal static class TransientInputFocusGuard
{
    private const uint GwHwndNext = 2;
    private const uint GwChild = 5;
    private const uint GaRoot = 2;
    private const long HwndClassificationCacheTtlMs = 1500;
    private const string ContentBridgeWindowClass = "Microsoft.UI.Content.DesktopChildSiteBridge";
    private const string CompositionBackdropBridgeWindowClass = "Windows.UI.Composition.DesktopWindowContentBridge";

    private struct CachedHwndClassification
    {
        public IntPtr Hwnd;
        public long ValidatedAtTick;
        public bool IsTextInputExperience;
    }

    private static readonly CachedHwndClassification[] s_hwndCache = new CachedHwndClassification[4];
    private static int s_hwndCacheWriteIndex;
    private static readonly object s_cacheLock = new();
    private static readonly ConditionalWeakTable<Control, DispatcherQueueTimer> s_blurWatchers = new();

    public static void ActivateWindowAndFocusIsland(
        Window? window,
        IntPtr windowHandle,
        bool clearNoActivate = true)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return;
        }

        if (clearNoActivate)
        {
            ClearNoActivateStyle(windowHandle);
        }

        if (Win32Helper.GetForegroundWindow() != windowHandle)
        {
            _ = DeskBox.Services.UIAccessRelayService.TryTransferForegroundIfHigherIntegrity(windowHandle);
            _ = Win32Helper.AllowSetForegroundWindow((uint)Environment.ProcessId);
            _ = Win32Helper.SetForegroundWindow(windowHandle);
            _ = SetActiveWindow(windowHandle);
            window?.Activate();
        }

        FocusContentIsland(windowHandle);
    }

    public static void SetActiveAndFocusIsland(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return;
        }

        _ = SetActiveWindow(windowHandle);
        FocusContentIsland(windowHandle);
    }

    public static void FocusContentIsland(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero ||
            !Win32Helper.IsWindow(windowHandle) ||
            IsFocusInsideContentIsland(windowHandle))
        {
            return;
        }

        IntPtr child = ResolveContentIslandChild(windowHandle);
        _ = SetFocus(child != IntPtr.Zero ? child : windowHandle);
    }

    public static bool IsFocusInsideContentIsland(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }

        IntPtr focused = GetFocus();
        if (focused == IntPtr.Zero || focused == windowHandle)
        {
            return false;
        }

        if (IsChild(windowHandle, focused) == 0)
        {
            IntPtr focusedRoot = Win32Helper.GetAncestor(focused, GaRoot);
            if (focusedRoot == IntPtr.Zero ||
                focused == focusedRoot ||
                !IsCurrentProcessPopupBridge(focusedRoot) ||
                GetWindow(focusedRoot, (uint)Win32Helper.GW_OWNER) != windowHandle)
            {
                return false;
            }
        }

        Span<char> classBuf = stackalloc char[96];
        int length = Win32Helper.GetClassName(focused, classBuf);
        ReadOnlySpan<char> className = length > 0 ? classBuf[..length] : ReadOnlySpan<char>.Empty;
        return !IsCompositionBackdropBridgeClass(className);
    }

    internal static IntPtr ResolveContentIslandChild(IntPtr windowHandle)
    {
        IntPtr preferredBridgeFallback = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        Span<char> classBuf = stackalloc char[96];
        Span<char> nestedBuf = stackalloc char[96];
        for (IntPtr cur = GetWindow(windowHandle, GwChild);
             cur != IntPtr.Zero;
             cur = GetWindow(cur, GwHwndNext))
        {
            int length = Win32Helper.GetClassName(cur, classBuf);
            ReadOnlySpan<char> className = length > 0 ? classBuf[..length] : ReadOnlySpan<char>.Empty;
            if (IsInputSiteWindowClass(className))
            {
                return cur;
            }

            if (IsPreferredContentIslandClass(className))
            {
                for (IntPtr nested = GetWindow(cur, GwChild);
                     nested != IntPtr.Zero;
                     nested = GetWindow(nested, GwHwndNext))
                {
                    int nestedLen = Win32Helper.GetClassName(nested, nestedBuf);
                    ReadOnlySpan<char> nestedClass = nestedLen > 0 ? nestedBuf[..nestedLen] : ReadOnlySpan<char>.Empty;
                    if (IsInputSiteWindowClass(nestedClass))
                    {
                        return nested;
                    }
                }

                if (preferredBridgeFallback == IntPtr.Zero)
                {
                    preferredBridgeFallback = cur;
                }
            }
            else if (fallback == IntPtr.Zero && !IsCompositionBackdropBridgeClass(className))
            {
                fallback = cur;
            }
        }

        return preferredBridgeFallback != IntPtr.Zero ? preferredBridgeFallback : fallback;
    }

    internal static bool IsInputSiteWindowClass(ReadOnlySpan<char> className) =>
        className.Equals("InputSiteWindowClass", StringComparison.OrdinalIgnoreCase) ||
        className.EndsWith(".InputSite.WindowClass", StringComparison.OrdinalIgnoreCase);

    internal static bool IsPreferredContentIslandClass(ReadOnlySpan<char> className) =>
        className.Equals(ContentBridgeWindowClass, StringComparison.OrdinalIgnoreCase) ||
        className.EndsWith(".Content.DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase) ||
        className.Equals("DesktopWindowXamlSource", StringComparison.OrdinalIgnoreCase) ||
        IsInputSiteWindowClass(className);

    internal static bool IsCompositionBackdropBridgeClass(ReadOnlySpan<char> className) =>
        className.Equals(CompositionBackdropBridgeWindowClass, StringComparison.OrdinalIgnoreCase);

    public static void FocusContentIslandIfForeground(IntPtr windowHandle)
    {
        if (windowHandle != IntPtr.Zero && Win32Helper.GetForegroundWindow() == windowHandle)
        {
            FocusContentIsland(windowHandle);
        }
    }

    public static void ClearNoActivateStyle(IntPtr windowHandle)
    {
        int exStyle = Win32Helper.GetWindowLong(windowHandle, Win32Helper.GWL_EXSTYLE);
        if ((exStyle & Win32Helper.WS_EX_NOACTIVATE) != 0)
        {
            _ = Win32Helper.SetWindowLong(
                windowHandle,
                Win32Helper.GWL_EXSTYLE,
                exStyle & ~Win32Helper.WS_EX_NOACTIVATE);
        }
    }

    public static bool IsInsideTextInputControl(DependencyObject? source)
    {
        for (DependencyObject? cur = source; cur is not null; cur = SafeGetParent(cur))
        {
            if (cur is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox)
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsVisualDescendantOf(DependencyObject? element, DependencyObject? ancestor)
    {
        if (element is null || ancestor is null)
        {
            return false;
        }

        for (DependencyObject? cur = element; cur is not null; cur = SafeGetParent(cur))
        {
            if (ReferenceEquals(cur, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    public static void EnsureControlFocusIfOutsideScope(
        FrameworkElement? scope,
        Control? focusTarget)
    {
        if (scope is null ||
            focusTarget is null ||
            !scope.IsLoaded ||
            !focusTarget.IsLoaded ||
            scope.XamlRoot is not { } xamlRoot ||
            !DeskBox.Views.WidgetWindowBase.IsOwnerWindowKeyboardFocused(scope))
        {
            return;
        }

        try
        {
            DependencyObject? focused =
                Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
            if (focused is not null && IsVisualDescendantOf(focused, scope))
            {
                return;
            }
        }
        catch
        {
            return;
        }

        focusTarget.Focus(FocusState.Programmatic);
    }

    public static bool IsHostingShellEditingTitle(DependencyObject? source)
    {
        for (DependencyObject? cur = source; cur is not null; cur = SafeGetParent(cur))
        {
            if (cur is DeskBox.Controls.WidgetShell { TitleEditorContent: not null })
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasActiveEditorOrShellTitleRename(FrameworkElement? context)
    {
        if (context is null)
        {
            return false;
        }

        if (IsHostingShellEditingTitle(context))
        {
            return true;
        }

        if (context.XamlRoot is { } xamlRoot)
        {
            try
            {
                if (IsInsideTextInputControl(
                        Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(xamlRoot) as DependencyObject))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    public static bool HasOpenPopupsInXamlRoot(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null)
        {
            return false;
        }

        try
        {
            return VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    // Menus, including search result view options, and IME windows can
    // temporarily take activation from a popup without dismissing it.
    internal static bool IsOwnedPopupOrTextInput(IntPtr owner, IntPtr foreground) =>
        Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOTOWNER) == owner ||
        IsCurrentProcessPopupBridge(foreground) ||
        IsWindowsTextInputExperienceWindow(foreground);

    public static bool IsCurrentProcessPopupBridge(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32Helper.IsWindow(hwnd))
        {
            return false;
        }

        IntPtr root = Win32Helper.GetAncestor(hwnd, GaRoot);
        IntPtr candidate = root != IntPtr.Zero ? root : hwnd;

        // Do not gate on candidate window visibility: during MenuFlyout teardown,
        // WinUI hides PopupWindowSiteBridge milliseconds before Win32 moves
        // GetForegroundWindow() away from it. Any PopupWindowSiteBridge / #32768
        // owned by this process is always a transient popup bridge, never a
        // competing top-level DeskBox window.
        _ = Win32Helper.GetWindowThreadProcessId(candidate, out uint pid);
        if (pid != (uint)Environment.ProcessId)
        {
            return false;
        }

        Span<char> classBuffer = stackalloc char[64];
        int length = Win32Helper.GetClassName(candidate, classBuffer);
        if (length <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> className = classBuffer[..length];
        return className.SequenceEqual("Microsoft.UI.Content.PopupWindowSiteBridge") ||
               className.SequenceEqual("#32768");
    }

    public static bool IsWindowsTextInputExperienceWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32Helper.IsWindow(hwnd))
        {
            return false;
        }

        long now = Environment.TickCount64;
        lock (s_cacheLock)
        {
            for (int i = 0; i < s_hwndCache.Length; i++)
            {
                ref CachedHwndClassification entry = ref s_hwndCache[i];
                if (entry.Hwnd == hwnd && now - entry.ValidatedAtTick < HwndClassificationCacheTtlMs)
                {
                    return entry.IsTextInputExperience;
                }
            }
        }

        bool result = ClassifyWindowsTextInputExperienceWindowCore(hwnd);
        lock (s_cacheLock)
        {
            s_hwndCache[s_hwndCacheWriteIndex] = new CachedHwndClassification
            {
                Hwnd = hwnd,
                ValidatedAtTick = now,
                IsTextInputExperience = result
            };
            s_hwndCacheWriteIndex = (s_hwndCacheWriteIndex + 1) % s_hwndCache.Length;
        }

        return result;
    }

    internal static bool IsKnownTextInputProcessOrClass(string className, string processName) =>
        IsKnownTextInputProcessOrClass(className.AsSpan(), processName);

    internal static bool IsKnownTextInputProcessOrClass(ReadOnlySpan<char> className, string processName)
    {
        if (className.IsEmpty && string.IsNullOrEmpty(processName))
        {
            return false;
        }

        // OS-standard IMM32 / TSF candidate & status UI window classes.
        if (className.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
            className.StartsWith("Microsoft.IME.UIManager.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrEmpty(processName))
        {
            return false;
        }

        if (className.Equals("#32770", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Windows 10/11 Modern Emoji / Clipboard / Voice / Candidate host & Touch Keyboard
        // (including Win10 19044 LTSC InputApp and Win11 24H2 XamlExplorerHostIslandWindow).
        if (string.Equals(processName, "TextInputHost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processName, "TabTip", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(processName, "InputApp", StringComparison.OrdinalIgnoreCase) ||
            processName.EndsWith(".TextInput.InputApp", StringComparison.OrdinalIgnoreCase))
        {
            return className.Contains("CoreWindow".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("InputSite".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("ApplicationFrameWindow".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("XamlExplorerHostIslandWindow".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("PopupHost".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("IPTip_Main_Window".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("IME".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        // First-party & major CJK out-of-process IME candidate/toolbar hosts.
        return string.Equals(processName, "chsime", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "chtspime", StringComparison.OrdinalIgnoreCase) ||
               processName.StartsWith("imjp", StringComparison.OrdinalIgnoreCase) ||
               processName.StartsWith("imkr", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "SogouCloud", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "SGTool", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "WeType", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "WeChatInput", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "WeChatIME", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "BaiduPinyin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "QQPYUserCenter", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(processName, "WeaselServer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Guards inline rename/edit <c>LostFocus</c> handlers against premature teardown when:
    /// (1) the editor was just opened (&lt; 300ms grace),
    /// (2) the user right-clicked the editor (<c>TextCommandBarFlyout</c> / <c>PopupWindowSiteBridge</c>), or
    /// (3) the user opened <c>Win + .</c> Emoji Picker or clicked an out-of-process IME candidate bar.
    /// When deferred due to (2) or (3), watches until the transient surface closes and either restores
    /// focus to <paramref name="editor"/> (if the host window stays active) or invokes
    /// <paramref name="commitOnExternalDismissAsync"/> (if the user clicked an external app).
    /// </summary>
    public static bool ShouldDeferInlineEditorBlurCommit(
        Control? editor,
        long openedAtTick,
        IntPtr hostWindowHandle = default,
        Func<bool>? isStillEditing = null,
        Func<Task>? commitOnExternalDismissAsync = null)
    {
        if (editor is TextBox tb &&
            openedAtTick != 0 &&
            InlineEditorFocus.TryRecoverFocusWithinGrace(openedAtTick, tb))
        {
            return true;
        }

        if (editor is null)
        {
            return false;
        }

        bool hasXamlPopup = HasOpenPopupsInXamlRoot(editor.XamlRoot);
        IntPtr fg = Win32Helper.GetForegroundWindow();
        bool hasBridgeOrIme = IsCurrentProcessPopupBridge(fg) || IsWindowsTextInputExperienceWindow(fg);
        if (!hasXamlPopup && !hasBridgeOrIme)
        {
            return false;
        }

        if (isStillEditing is not null && commitOnExternalDismissAsync is not null)
        {
            IntPtr resolvedHost = hostWindowHandle != IntPtr.Zero
                ? hostWindowHandle
                : ResolveOwnerWindowHandle(editor);
            StartTransientBlurWatcher(editor, resolvedHost, isStillEditing, commitOnExternalDismissAsync);
        }

        return true;
    }

    public static IntPtr ResolveOwnerWindowHandle(DependencyObject? element)
    {
        if (element is FrameworkElement fe &&
            DeskBox.Views.WidgetEditorPopoverWindow.ResolveOwnerWindowHandle(fe) is var resolved &&
            resolved != IntPtr.Zero)
        {
            return resolved;
        }

        return Win32Helper.GetForegroundWindow();
    }

    public static void WatchPopupWindowInputExperienceFocus(
        DispatcherQueue? dispatcherQueue,
        IntPtr hostWindowHandle,
        Func<bool> isStillOpen,
        Action onDismissedExternally)
    {
        if (dispatcherQueue is null || hostWindowHandle == IntPtr.Zero)
        {
            return;
        }

        DispatcherQueueTimer timer = dispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (!isStillOpen() || !Win32Helper.IsWindow(hostWindowHandle))
            {
                timer.Stop();
                return;
            }

            IntPtr fg = Win32Helper.GetForegroundWindow();
            if (fg == hostWindowHandle)
            {
                FocusContentIsland(hostWindowHandle);
                timer.Stop();
                return;
            }

            if (IsWindowsTextInputExperienceWindow(fg) || IsCurrentProcessPopupBridge(fg))
            {
                return;
            }

            if (fg == IntPtr.Zero && IsCursorInsideWindow(hostWindowHandle))
            {
                return;
            }

            timer.Stop();
            onDismissedExternally();
        };
        timer.Start();
    }

    private static void StartTransientBlurWatcher(
        Control editor,
        IntPtr hostWindowHandle,
        Func<bool> isStillEditing,
        Func<Task> commitOnExternalDismissAsync)
    {
        DispatcherQueue? dq = editor.DispatcherQueue;
        if (dq is null)
        {
            return;
        }

        if (s_blurWatchers.TryGetValue(editor, out DispatcherQueueTimer? existingTimer))
        {
            existingTimer.Stop();
            s_blurWatchers.Remove(editor);
        }

        DispatcherQueueTimer timer = dq.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(180);
        timer.IsRepeating = true;
        s_blurWatchers.AddOrUpdate(editor, timer);

        void StopWatcher()
        {
            timer.Stop();
            s_blurWatchers.Remove(editor);
        }

        timer.Tick += async (_, _) =>
        {
            if (!isStillEditing() || !editor.IsLoaded || editor.Visibility != Visibility.Visible)
            {
                StopWatcher();
                return;
            }

            if (editor.FocusState != FocusState.Unfocused)
            {
                // Focus already returned to the editor; future LostFocus will handle commit.
                StopWatcher();
                return;
            }

            bool hasXamlPopup = HasOpenPopupsInXamlRoot(editor.XamlRoot);
            IntPtr fg = Win32Helper.GetForegroundWindow();
            if (hasXamlPopup || IsCurrentProcessPopupBridge(fg) || IsWindowsTextInputExperienceWindow(fg))
            {
                return;
            }

            StopWatcher();

            if (hostWindowHandle != IntPtr.Zero &&
                (fg == hostWindowHandle ||
                 (fg == IntPtr.Zero && IsCursorInsideWindow(hostWindowHandle))))
            {
                FocusContentIsland(hostWindowHandle);
                _ = editor.Focus(FocusState.Programmatic);
                return;
            }

            try
            {
                await commitOnExternalDismissAsync();
            }
            catch (Exception ex)
            {
                App.Log($"[TransientInputFocusGuard] External dismiss commit failed: {ex}");
            }
        };

        timer.Start();
    }

    private static bool IsCursorInsideWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero &&
        Win32Helper.GetCursorPos(out Win32Helper.POINT pt) &&
        Win32Helper.GetWindowRect(hwnd, out Win32Helper.RECT r) &&
        pt.X >= r.Left && pt.X < r.Right &&
        pt.Y >= r.Top && pt.Y < r.Bottom;

    private static bool ClassifyWindowsTextInputExperienceWindowCore(IntPtr hwnd)
    {
        Span<char> classBuf = stackalloc char[96];
        int classLen = Win32Helper.GetClassName(hwnd, classBuf);
        ReadOnlySpan<char> className = classLen > 0 ? classBuf[..classLen] : ReadOnlySpan<char>.Empty;

        if (className.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
            className.StartsWith("Microsoft.IME.UIManager.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _ = Win32Helper.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return false;
        }

        string procName = ProcessImageNameResolver.GetProcessName(pid);
        if (string.Equals(procName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
            className.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            for (IntPtr child = GetWindow(hwnd, GwChild);
                 child != IntPtr.Zero;
                 child = GetWindow(child, GwHwndNext))
            {
                _ = Win32Helper.GetWindowThreadProcessId(child, out uint childPid);
                if (childPid != 0 && childPid != pid)
                {
                    procName = ProcessImageNameResolver.GetProcessName(childPid);
                    break;
                }
            }
        }

        return IsKnownTextInputProcessOrClass(className, procName);
    }

    private static DependencyObject? SafeGetParent(DependencyObject node)
    {
        try
        {
            return VisualTreeHelper.GetParent(node);
        }
        catch
        {
            return null;
        }
    }
}

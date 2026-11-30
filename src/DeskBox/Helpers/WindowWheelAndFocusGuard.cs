using System.Runtime.CompilerServices;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using static DeskBox.Platform.MonitorAndBackdropInterop;

namespace DeskBox.Helpers;

/// <summary>
/// Pure, allocation-free nesting gate that distinguishes <c>WM_MOUSEWHEEL</c> /
/// <c>WM_MOUSEHWHEEL</c> messages delivered directly to a top-level host HWND
/// (when Win32 focus sits on the outer frame / Win10 backdrop bridge with
/// <c>MouseWheelRouting=0</c>, or when a mouse utility targets <c>GA_ROOT</c>)
/// from unhandled island wheel messages bubbling synchronously back up via
/// <c>DefWindowProc</c> (including <c>PopupRoot</c>, <c>ContentDialog</c>, and
/// constrained <c>ComboBox</c> popups).
/// </summary>
internal struct WheelForwardGate
{
    private int _islandWheelDepth;

    public bool IsInsideIslandWheel => _islandWheelDepth > 0;

    public void EnterIslandWheel() => _islandWheelDepth++;

    public void ExitIslandWheel()
    {
        if (_islandWheelDepth > 0)
        {
            _islandWheelDepth--;
        }
    }

    public readonly bool ShouldForwardHostWheelToIsland(bool hasSubclassedIsland) =>
        hasSubclassedIsland && _islandWheelDepth == 0;
}

/// <summary>
/// Unified Win32 + XAML input-island guard for scrollable DeskBox windows:
/// <list type="number">
/// <item>Moves stranded Win32 keyboard focus from the outer top-level HWND or
/// Win10 <c>DesktopWindowContentBridge</c> into <c>InputSiteWindowClass</c>
/// after activation (deferred outside native callback frames and suppressed
/// while popups/flyouts or <c>DesktopPinned</c> resting mode own focus).</item>
/// <item>Forwards direct top-level <c>WM_MOUSEWHEEL</c> / <c>WM_MOUSEHWHEEL</c>
/// messages into <c>InputSiteWindowClass</c> via <c>PostMessage</c> (keeping
/// XAML dispatch at <c>CallbackDepth == 0</c>) without re-sending unhandled
/// child-bubbled wheel events.</item>
/// <item>Opens UIPI <c>WM_MOUSEWHEEL</c> / <c>WM_MOUSEHWHEEL</c> filters across
/// the host, bridge, and input-site HWNDs when running elevated so medium-IL
/// mouse utilities using <c>PostMessage</c>/<c>SendMessage</c> are not dropped.</item>
/// <item>Provides a zero-overhead fallback when the OS <c>SPI_GETWHEELSCROLLLINES</c>
/// or <c>SPI_GETWHEELSCROLLCHARS</c> setting has been corrupted to <c>0</c>.</item>
/// </list>
/// </summary>
internal sealed class WindowWheelAndFocusGuard : IDisposable
{
    private const uint GwChild = 5;
    private const uint GwHwndNext = 2;
    private const int StandardWheelDelta = 120;
    private const double FallbackPixelsPerNotch = 72.0;
    private const long WheelLinesCacheTtlMs = 5000;
    private const long BurstOffsetWindowMs = 180;

    private static readonly UIntPtr GuardSubclassId = new(0xDDBA);
    private static readonly UIntPtr IslandWheelSubclassId = new(0xDDBB);

    private static readonly object s_activeGuardsGate = new();
    private static readonly Dictionary<IntPtr, WindowWheelAndFocusGuard> s_activeGuards = [];

    private static long s_cachedWheelLinesCheckedAtTick;
    private static uint s_cachedWheelScrollLines = 3;
    private static int s_loggedZeroWheelLines;

    private static long s_cachedWheelCharsCheckedAtTick;
    private static uint s_cachedWheelScrollChars = 3;
    private static int s_loggedZeroWheelChars;

    private readonly Window _window;
    private readonly IntPtr _windowHandle;
    private readonly Func<FrameworkElement?> _rootElementProvider;
    private readonly Func<bool>? _shouldSuppressActivateFocus;
    private readonly Win32Helper.SubclassProc _hostSubclassProc;
    private readonly Win32Helper.SubclassProc _islandSubclassProc;
    private readonly PointerEventHandler _rootPointerWheelHandler;
    private readonly RoutedEventHandler _rootLoadedHandler;
    private readonly HashSet<IntPtr> _allowedWheelHwnds = [];
    private readonly ConditionalWeakTable<ScrollViewer, PendingScrollTarget> _pendingZeroLineTargets = new();

    private sealed class PendingScrollTarget
    {
        public double VerticalTarget;
        public long VerticalTickMs;
        public double HorizontalTarget;
        public long HorizontalTickMs;
    }

    private FrameworkElement? _hookedRootElement;
    private WheelForwardGate _forwardGate;
    private IntPtr _subclassedIslandHwnd;
    private bool _hostSubclassInstalled;
    private bool _islandSubclassInstalled;
    private bool _focusCheckQueued;
    private bool _disposed;

    private WindowWheelAndFocusGuard(
        Window window,
        IntPtr windowHandle,
        Func<FrameworkElement?>? rootElementProvider,
        Func<bool>? shouldSuppressActivateFocus)
    {
        _window = window;
        _windowHandle = windowHandle;
        _rootElementProvider = rootElementProvider ?? (() => window.Content as FrameworkElement);
        _shouldSuppressActivateFocus = shouldSuppressActivateFocus;
        _rootPointerWheelHandler = OnRootPointerWheelChanged;
        _rootLoadedHandler = OnRootElementLoaded;
        _hostSubclassProc = CallbackDepth.WrapSubclassProc(WindowSubclassProc);
        _islandSubclassProc = IslandSubclassProc;

        _hostSubclassInstalled = Win32Helper.SetWindowSubclass(
            _windowHandle,
            _hostSubclassProc,
            GuardSubclassId,
            UIntPtr.Zero);

        _window.Activated += OnWindowActivated;
        _window.Closed += OnWindowClosed;

        SyncRootElementHook();
        EnsureIslandSubclassInstalled();
        EnsureElevatedWheelFilterApplied();
    }

    public static WindowWheelAndFocusGuard? Attach(
        Window? window,
        IntPtr windowHandle,
        Func<FrameworkElement?>? rootElementProvider = null,
        Func<bool>? shouldSuppressActivateFocus = null)
    {
        if (window is null || windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return null;
        }

        lock (s_activeGuardsGate)
        {
            if (s_activeGuards.TryGetValue(windowHandle, out WindowWheelAndFocusGuard? existing) &&
                !existing._disposed)
            {
                return existing;
            }

            var guard = new WindowWheelAndFocusGuard(
                window,
                windowHandle,
                rootElementProvider,
                shouldSuppressActivateFocus);
            s_activeGuards[windowHandle] = guard;
            return guard;
        }
    }

    public void NotifyContentRootChanged()
    {
        if (_disposed)
        {
            return;
        }

        SyncRootElementHook();
        EnsureIslandSubclassInstalled();
        EnsureElevatedWheelFilterApplied();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (s_activeGuardsGate)
        {
            if (s_activeGuards.TryGetValue(_windowHandle, out WindowWheelAndFocusGuard? registered) &&
                ReferenceEquals(registered, this))
            {
                s_activeGuards.Remove(_windowHandle);
            }
        }

        try
        {
            _window.Activated -= OnWindowActivated;
        }
        catch
        {
        }

        try
        {
            _window.Closed -= OnWindowClosed;
        }
        catch
        {
        }

        DetachRootElementHook();
        RemoveIslandSubclass();
        RemoveHostSubclass();
        _allowedWheelHwnds.Clear();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args) => Dispose();

    private void OnRootElementLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        EnsureIslandSubclassInstalled();
        EnsureElevatedWheelFilterApplied();
        ScheduleFocusIslandCheck();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_disposed || args.WindowActivationState == WindowActivationState.Deactivated)
        {
            return;
        }

        SyncRootElementHook();
        EnsureIslandSubclassInstalled();
        EnsureElevatedWheelFilterApplied();
        ScheduleFocusIslandCheck();
    }

    private void ScheduleFocusIslandCheck()
    {
        if (_disposed || _focusCheckQueued)
        {
            return;
        }

        _focusCheckQueued = true;
        UiDispatch.PostAfterCallback(() =>
        {
            _focusCheckQueued = false;
            if (_disposed || !Win32Helper.IsWindowInCurrentProcess(_windowHandle))
            {
                return;
            }

            SyncRootElementHook();
            EnsureIslandSubclassInstalled();
            EnsureElevatedWheelFilterApplied();

            if (_shouldSuppressActivateFocus?.Invoke() == true)
            {
                return;
            }

            if (Win32Helper.GetForegroundWindow() != _windowHandle)
            {
                return;
            }

            int exStyle = Win32Helper.GetWindowLong(_windowHandle, Win32Helper.GWL_EXSTYLE);
            if ((exStyle & Win32Helper.WS_EX_NOACTIVATE) != 0)
            {
                return;
            }

            FrameworkElement? root = _hookedRootElement ?? _rootElementProvider();
            if (root?.XamlRoot is { } xamlRoot &&
                TransientInputFocusGuard.HasOpenPopupsInXamlRoot(xamlRoot))
            {
                return;
            }

            TransientInputFocusGuard.FocusContentIsland(_windowHandle);
        });
    }

    private void OnRootPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || e.Handled || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
        {
            return;
        }

        if (Win32Helper.IsKeyPressed(VirtualKey.Control))
        {
            return;
        }

        if ((_hookedRootElement ?? _rootElementProvider()) is not { } root)
        {
            return;
        }

        PointerPointProperties props = e.GetCurrentPoint(root).Properties;
        bool zeroSetting = props.IsHorizontalMouseWheel
            ? IsSystemWheelScrollCharsZero()
            : IsSystemWheelScrollLinesZero();
        if (zeroSetting)
        {
            TryApplyZeroWheelLinesFallback(e, root, props);
        }
    }

    private IntPtr WindowSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData)
    {
        if (message == (uint)Win32Helper.WM_NCDESTROY)
        {
            Dispose();
            return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
        }

        if (!_disposed &&
            (message == (uint)Win32Helper.WM_MOUSEWHEEL ||
             message == (uint)Win32Helper.WM_MOUSEHWHEEL))
        {
            EnsureElevatedWheelFilterApplied();

            bool hasIslandSubclass = EnsureIslandSubclassInstalled();
            if (_forwardGate.ShouldForwardHostWheelToIsland(hasIslandSubclass) &&
                Win32Helper.PostMessage(_subclassedIslandHwnd, message, wParam, lParam))
            {
                return IntPtr.Zero;
            }
        }

        return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private IntPtr IslandSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData)
    {
        if (message == (uint)Win32Helper.WM_NCDESTROY)
        {
            _islandSubclassInstalled = false;
            if (_subclassedIslandHwnd == hWnd)
            {
                _subclassedIslandHwnd = IntPtr.Zero;
            }

            try
            {
                _ = Win32Helper.RemoveWindowSubclass(hWnd, _islandSubclassProc, IslandWheelSubclassId);
            }
            catch
            {
            }

            return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
        }

        if (message == (uint)Win32Helper.WM_MOUSEWHEEL ||
            message == (uint)Win32Helper.WM_MOUSEHWHEEL)
        {
            _forwardGate.EnterIslandWheel();
            try
            {
                return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
            }
            catch
            {
                return IntPtr.Zero;
            }
            finally
            {
                _forwardGate.ExitIslandWheel();
            }
        }

        try
        {
            return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private bool EnsureIslandSubclassInstalled()
    {
        if (_disposed || _windowHandle == IntPtr.Zero)
        {
            return false;
        }

        if (_islandSubclassInstalled &&
            _subclassedIslandHwnd != IntPtr.Zero &&
            Win32Helper.IsWindow(_subclassedIslandHwnd))
        {
            return true;
        }

        _islandSubclassInstalled = false;
        _subclassedIslandHwnd = IntPtr.Zero;

        IntPtr islandHwnd = ResolveForwardableIslandChild(_windowHandle);
        if (islandHwnd == IntPtr.Zero ||
            islandHwnd == _windowHandle ||
            !Win32Helper.IsWindow(islandHwnd) ||
            !IsSameThreadWindow(islandHwnd))
        {
            return false;
        }

        bool installed = Win32Helper.SetWindowSubclass(
            islandHwnd,
            _islandSubclassProc,
            IslandWheelSubclassId,
            UIntPtr.Zero);
        if (!installed)
        {
            return false;
        }

        _subclassedIslandHwnd = islandHwnd;
        _islandSubclassInstalled = true;
        return true;
    }

    private static IntPtr ResolveForwardableIslandChild(IntPtr windowHandle)
    {
        IntPtr xamlSourceFallback = IntPtr.Zero;
        Span<char> classBuf = stackalloc char[96];
        Span<char> nestedBuf = stackalloc char[96];
        for (IntPtr cur = GetWindow(windowHandle, GwChild);
             cur != IntPtr.Zero;
             cur = GetWindow(cur, GwHwndNext))
        {
            int length = Win32Helper.GetClassName(cur, classBuf);
            ReadOnlySpan<char> className = length > 0 ? classBuf[..length] : ReadOnlySpan<char>.Empty;
            if (TransientInputFocusGuard.IsInputSiteWindowClass(className))
            {
                return cur;
            }

            if (TransientInputFocusGuard.IsPreferredContentIslandClass(className))
            {
                for (IntPtr nested = GetWindow(cur, GwChild);
                     nested != IntPtr.Zero;
                     nested = GetWindow(nested, GwHwndNext))
                {
                    int nestedLen = Win32Helper.GetClassName(nested, nestedBuf);
                    ReadOnlySpan<char> nestedClass = nestedLen > 0 ? nestedBuf[..nestedLen] : ReadOnlySpan<char>.Empty;
                    if (TransientInputFocusGuard.IsInputSiteWindowClass(nestedClass))
                    {
                        return nested;
                    }
                }

                if (xamlSourceFallback == IntPtr.Zero &&
                    className.Equals("DesktopWindowXamlSource", StringComparison.OrdinalIgnoreCase))
                {
                    xamlSourceFallback = cur;
                }
            }
        }

        return xamlSourceFallback;
    }

    private static bool IsSameThreadWindow(IntPtr hwnd)
    {
        uint windowThreadId = Win32Helper.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId &&
               windowThreadId != 0 &&
               windowThreadId == Win32Helper.GetCurrentThreadId();
    }

    private void SyncRootElementHook()
    {
        FrameworkElement? currentRoot;
        try
        {
            currentRoot = _rootElementProvider();
        }
        catch
        {
            currentRoot = null;
        }

        if (ReferenceEquals(_hookedRootElement, currentRoot))
        {
            return;
        }

        DetachRootElementHook();
        if (currentRoot is null)
        {
            return;
        }

        _hookedRootElement = currentRoot;
        currentRoot.Loaded += _rootLoadedHandler;
        currentRoot.AddHandler(
            UIElement.PointerWheelChangedEvent,
            _rootPointerWheelHandler,
            handledEventsToo: true);
    }

    private void DetachRootElementHook()
    {
        if (_hookedRootElement is not { } root)
        {
            return;
        }

        _hookedRootElement = null;
        try
        {
            root.Loaded -= _rootLoadedHandler;
            root.RemoveHandler(UIElement.PointerWheelChangedEvent, _rootPointerWheelHandler);
        }
        catch
        {
        }
    }

    private void RemoveIslandSubclass()
    {
        if (!_islandSubclassInstalled || _subclassedIslandHwnd == IntPtr.Zero)
        {
            _islandSubclassInstalled = false;
            _subclassedIslandHwnd = IntPtr.Zero;
            return;
        }

        IntPtr islandHwnd = _subclassedIslandHwnd;
        _islandSubclassInstalled = false;
        _subclassedIslandHwnd = IntPtr.Zero;
        try
        {
            _ = Win32Helper.RemoveWindowSubclass(
                islandHwnd,
                _islandSubclassProc,
                IslandWheelSubclassId);
        }
        catch
        {
        }
    }

    private void RemoveHostSubclass()
    {
        if (!_hostSubclassInstalled || _windowHandle == IntPtr.Zero)
        {
            return;
        }

        _hostSubclassInstalled = false;
        try
        {
            _ = Win32Helper.RemoveWindowSubclass(
                _windowHandle,
                _hostSubclassProc,
                GuardSubclassId);
        }
        catch
        {
        }
    }

    private void EnsureElevatedWheelFilterApplied()
    {
        if (!DragDropPermissionService.IsCurrentProcessElevatedCached() ||
            _windowHandle == IntPtr.Zero ||
            !Win32Helper.IsWindow(_windowHandle))
        {
            return;
        }

        if (_allowedWheelHwnds.Contains(_windowHandle) &&
            (_subclassedIslandHwnd == IntPtr.Zero || _allowedWheelHwnds.Contains(_subclassedIslandHwnd)))
        {
            return;
        }

        if (_allowedWheelHwnds.Add(_windowHandle))
        {
            Win32Helper.AllowMouseWheelMessages(_windowHandle);
        }

        Span<char> classBuf = stackalloc char[96];
        Span<char> nestedBuf = stackalloc char[96];
        for (IntPtr child = GetWindow(_windowHandle, GwChild);
             child != IntPtr.Zero;
             child = GetWindow(child, GwHwndNext))
        {
            int len = Win32Helper.GetClassName(child, classBuf);
            ReadOnlySpan<char> className = len > 0 ? classBuf[..len] : ReadOnlySpan<char>.Empty;
            if (!TransientInputFocusGuard.IsPreferredContentIslandClass(className))
            {
                continue;
            }

            if (_allowedWheelHwnds.Add(child))
            {
                Win32Helper.AllowMouseWheelMessages(child);
            }

            for (IntPtr nested = GetWindow(child, GwChild);
                 nested != IntPtr.Zero;
                 nested = GetWindow(nested, GwHwndNext))
            {
                int nestedLen = Win32Helper.GetClassName(nested, nestedBuf);
                ReadOnlySpan<char> nestedClass = nestedLen > 0 ? nestedBuf[..nestedLen] : ReadOnlySpan<char>.Empty;
                if (TransientInputFocusGuard.IsInputSiteWindowClass(nestedClass) &&
                    _allowedWheelHwnds.Add(nested))
                {
                    Win32Helper.AllowMouseWheelMessages(nested);
                }
            }
        }
    }

    private static bool IsSystemWheelScrollLinesZero()
    {
        long now = Environment.TickCount64;
        long lastChecked = Interlocked.Read(ref s_cachedWheelLinesCheckedAtTick);
        if (lastChecked != 0 && now - lastChecked < WheelLinesCacheTtlMs)
        {
            return Volatile.Read(ref s_cachedWheelScrollLines) == 0;
        }

        uint resolved = Win32Helper.TryGetWheelScrollLines(out uint lines) ? lines : 3u;
        Volatile.Write(ref s_cachedWheelScrollLines, resolved);
        Interlocked.Exchange(ref s_cachedWheelLinesCheckedAtTick, now);

        if (resolved == 0 && Interlocked.Exchange(ref s_loggedZeroWheelLines, 1) == 0)
        {
            App.Log("[Input] System SPI_GETWHEELSCROLLLINES=0 detected; enabling mouse-wheel fallback.");
        }

        return resolved == 0;
    }

    private static bool IsSystemWheelScrollCharsZero()
    {
        long now = Environment.TickCount64;
        long lastChecked = Interlocked.Read(ref s_cachedWheelCharsCheckedAtTick);
        if (lastChecked != 0 && now - lastChecked < WheelLinesCacheTtlMs)
        {
            return Volatile.Read(ref s_cachedWheelScrollChars) == 0;
        }

        uint resolved = Win32Helper.TryGetWheelScrollChars(out uint chars) ? chars : 3u;
        Volatile.Write(ref s_cachedWheelScrollChars, resolved);
        Interlocked.Exchange(ref s_cachedWheelCharsCheckedAtTick, now);

        if (resolved == 0 && Interlocked.Exchange(ref s_loggedZeroWheelChars, 1) == 0)
        {
            App.Log("[Input] System SPI_GETWHEELSCROLLCHARS=0 detected; enabling horizontal mouse-wheel fallback.");
        }

        return resolved == 0;
    }

    private void TryApplyZeroWheelLinesFallback(
        PointerRoutedEventArgs e,
        FrameworkElement root,
        PointerPointProperties props)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        int delta = props.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        bool horizontal = props.IsHorizontalMouseWheel || Win32Helper.IsKeyPressed(VirtualKey.Shift);
        double step = (delta / (double)StandardWheelDelta) * FallbackPixelsPerNotch;
        long now = Environment.TickCount64;

        for (DependencyObject? current = source;
             current is not null;
             current = SafeGetVisualParent(current))
        {
            if (current is not ScrollViewer scroller)
            {
                continue;
            }

            PendingScrollTarget pending = _pendingZeroLineTargets.GetOrCreateValue(scroller);
            if (horizontal)
            {
                if (scroller.HorizontalScrollMode == ScrollMode.Disabled ||
                    scroller.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled ||
                    scroller.ScrollableWidth <= 0.5)
                {
                    continue;
                }

                double deltaX = props.IsHorizontalMouseWheel ? step : -step;
                double baseX = now - pending.HorizontalTickMs <= BurstOffsetWindowMs
                    ? pending.HorizontalTarget
                    : scroller.HorizontalOffset;
                double targetX = Math.Clamp(baseX + deltaX, 0, scroller.ScrollableWidth);
                if (Math.Abs(targetX - scroller.HorizontalOffset) > 0.1 &&
                    scroller.ChangeView(targetX, null, null, disableAnimation: false))
                {
                    pending.HorizontalTarget = targetX;
                    pending.HorizontalTickMs = now;
                    e.Handled = true;
                    return;
                }
            }
            else
            {
                if (scroller.VerticalScrollMode == ScrollMode.Disabled ||
                    scroller.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ||
                    scroller.ScrollableHeight <= 0.5)
                {
                    continue;
                }

                double baseY = now - pending.VerticalTickMs <= BurstOffsetWindowMs
                    ? pending.VerticalTarget
                    : scroller.VerticalOffset;
                double targetY = Math.Clamp(baseY - step, 0, scroller.ScrollableHeight);
                if (Math.Abs(targetY - scroller.VerticalOffset) > 0.1 &&
                    scroller.ChangeView(null, targetY, null, disableAnimation: false))
                {
                    pending.VerticalTarget = targetY;
                    pending.VerticalTickMs = now;
                    e.Handled = true;
                    return;
                }
            }
        }
    }

    private static DependencyObject? SafeGetVisualParent(DependencyObject node)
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

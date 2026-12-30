using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services.Display;
using Microsoft.UI.Dispatching;
using static DeskBox.Platform.MonitorAndBackdropInterop;

namespace DeskBox.Services;

/// <summary>
/// Tracks per-monitor occlusion caused by maximized, borderless work-area-filling,
/// or fullscreen non-DeskBox application windows so desktop-layer widgets on
/// occluded monitors can suspend timers and visual updates without hiding their HWNDs.
/// </summary>
public sealed unsafe class MonitorOcclusionTracker : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectReorder = 0x8004;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint EventObjectCloaked = 0x8017;
    private const uint EventObjectUncloaked = 0x8018;

    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const int ObjIdWindow = 0;

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExLayered = 0x00080000L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint LwaAlpha = 0x00000002;

    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const uint MonitorDefaultToNull = 0;
    private const uint MonitorDefaultToNearest = 2;

    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(150);
    public const double WorkAreaCoverageThreshold = 0.98;

    private const int HookStopTimeoutMs = 350;

    private static MonitorOcclusionTracker? s_activeInstance;

    private readonly object _hookSync = new();
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Func<IntPtr, bool> _isDeskBoxWindow;
    private readonly TimeSpan _debounceInterval;
    private readonly Dictionary<IntPtr, MonitorBounds> _monitorsScratch = new(4);
    private readonly List<WindowOcclusionCandidate> _candidatesScratch = new(32);
    private readonly EnumContext _enumContext;
    private DispatcherQueueTimer? _debounceTimer;
    private DispatcherQueueTimer? _safetyNetTimer;
    private int _safetyNetUnchangedChecks;
    private bool _confirmationPending;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private long _hookGeneration;
    private HashSet<IntPtr> _occludedMonitors = [];
    private int _debouncePending;
    private int _foregroundSyncPending;
    private int _desktopLayerSignalPending;
    private bool _started;
    private volatile bool _paused;
    private volatile bool _disposed;

    public event Action<IReadOnlySet<IntPtr>>? OccludedMonitorsChanged;
    public event Action? ForegroundWindowChanged;
    internal event Action? WindowMinimizing;
    internal event Action? DesktopLayerEventsSettled;

    public MonitorOcclusionTracker(
        DispatcherQueue dispatcherQueue,
        Func<IntPtr, bool> isDeskBoxWindow,
        TimeSpan? debounceInterval = null)
    {
        _dispatcherQueue = dispatcherQueue ?? throw new ArgumentNullException(nameof(dispatcherQueue));
        _isDeskBoxWindow = isDeskBoxWindow ?? throw new ArgumentNullException(nameof(isDeskBoxWindow));
        _debounceInterval = debounceInterval ?? DefaultDebounceInterval;
        _enumContext = new EnumContext(this, _monitorsScratch, _candidatesScratch);
    }

    public IReadOnlySet<IntPtr> OccludedMonitors => _occludedMonitors;

    public bool IsPaused => _paused;

    public bool IsHookThreadRunning
    {
        get
        {
            lock (_hookSync)
            {
                return _hookThread?.IsAlive == true;
            }
        }
    }

    public bool IsMonitorOccluded(IntPtr hMonitor) =>
        hMonitor != IntPtr.Zero && _occludedMonitors.Contains(hMonitor);

    public static IntPtr GetMonitorFromWindow(IntPtr hwnd) =>
        hwnd == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(hwnd, MonitorDefaultToNearest);

    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(Start);
            return;
        }

        _started = true;
        Volatile.Write(ref s_activeInstance, this);

        _debounceTimer = _dispatcherQueue.CreateTimer();
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Interval = _debounceInterval;
        _debounceTimer.Tick += OnDebounceTimerTick;

        _safetyNetTimer = _dispatcherQueue.CreateTimer();
        _safetyNetTimer.IsRepeating = false;
        _safetyNetTimer.Tick += OnSafetyNetTimerTick;

        if (!_paused)
        {
            EnsureHookThreadStarted();
            RefreshNow();
        }
    }

    public void SetPaused(bool paused)
    {
        if (_disposed || _paused == paused)
        {
            return;
        }

        _paused = paused;
        if (paused)
        {
            Interlocked.Exchange(ref _debouncePending, 0);
            Interlocked.Exchange(ref _foregroundSyncPending, 0);
            Interlocked.Exchange(ref _desktopLayerSignalPending, 0);
            StopHookThread();
            if (_dispatcherQueue.HasThreadAccess)
            {
                _debounceTimer?.Stop();
                StopSafetyNetOnUiThread();
                if (_occludedMonitors.Count > 0)
                {
                    _occludedMonitors = [];
                    OccludedMonitorsChanged?.Invoke(_occludedMonitors);
                }
            }
            else
            {
                _dispatcherQueue.TryEnqueue(() =>
                {
                    _debounceTimer?.Stop();
                    if (_paused)
                    {
                        StopSafetyNetOnUiThread();
                    }

                    if (_paused && _occludedMonitors.Count > 0)
                    {
                        _occludedMonitors = [];
                        OccludedMonitorsChanged?.Invoke(_occludedMonitors);
                    }
                });
            }

            return;
        }

        if (_started)
        {
            EnsureHookThreadStarted();
            RefreshNow();
        }
    }

    private void EnsureHookThreadStarted()
    {
        lock (_hookSync)
        {
            if (_disposed || _paused || _hookThread is { IsAlive: true })
            {
                return;
            }

            long generation = ++_hookGeneration;
            var thread = new Thread(() => HookThreadMain(generation))
            {
                IsBackground = true,
                Name = "DeskBox.MonitorOcclusionHook",
                Priority = ThreadPriority.Normal
            };
            _hookThread = thread;
            thread.Start();
        }
    }

    private void StopHookThread()
    {
        Thread? thread;
        uint threadId;
        lock (_hookSync)
        {
            _hookGeneration++;
            thread = _hookThread;
            threadId = _hookThreadId;
        }

        if (thread is null)
        {
            return;
        }

        if (threadId != 0)
        {
            _ = Win32Helper.PostThreadMessage(
                threadId,
                Win32Helper.WM_QUIT,
                UIntPtr.Zero,
                IntPtr.Zero);
        }

        if (thread != Thread.CurrentThread)
        {
            _ = thread.Join(HookStopTimeoutMs);
        }

        lock (_hookSync)
        {
            if (ReferenceEquals(_hookThread, thread) && !thread.IsAlive)
            {
                _hookThread = null;
                _hookThreadId = 0;
            }
        }
    }

    private void HookThreadMain(long generation)
    {
        IntPtr foregroundHook = IntPtr.Zero;
        IntPtr minimizeHook = IntPtr.Zero;
        IntPtr objectVisibilityHook = IntPtr.Zero;
        IntPtr locationHook = IntPtr.Zero;
        IntPtr cloakHook = IntPtr.Zero;

        try
        {
            uint threadId = Win32Helper.GetCurrentThreadId();
            _ = Win32Helper.PeekMessage(
                out _,
                IntPtr.Zero,
                0,
                0,
                Win32Helper.PM_NOREMOVE);

            lock (_hookSync)
            {
                if (_disposed || _paused || generation != _hookGeneration)
                {
                    return;
                }

                _hookThreadId = threadId;
            }

            uint flags = WinEventOutOfContext | WinEventSkipOwnProcess;
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int, int, uint, uint, void> callback = &OnWinEventCallback;

            // Observe own-process foreground transitions too so raising or clicking a DeskBox
            // widget while a foreign window was maximized immediately clears monitor occlusion.
            foregroundHook = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                IntPtr.Zero,
                callback,
                0,
                0,
                WinEventOutOfContext);
            minimizeHook = SetWinEventHook(
                EventSystemMinimizeStart,
                EventSystemMinimizeEnd,
                IntPtr.Zero,
                callback,
                0,
                0,
                flags);
            objectVisibilityHook = SetWinEventHook(
                EventObjectDestroy,
                EventObjectReorder,
                IntPtr.Zero,
                callback,
                0,
                0,
                flags);
            locationHook = SetWinEventHook(
                EventObjectLocationChange,
                EventObjectLocationChange,
                IntPtr.Zero,
                callback,
                0,
                0,
                flags);
            cloakHook = SetWinEventHook(
                EventObjectCloaked,
                EventObjectUncloaked,
                IntPtr.Zero,
                callback,
                0,
                0,
                flags);

            while (Win32Helper.GetMessage(out Win32Helper.MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                if (_disposed || _paused || Volatile.Read(ref _hookGeneration) != generation)
                {
                    break;
                }

                _ = Win32Helper.TranslateMessage(in message);
                _ = Win32Helper.DispatchMessage(in message);
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Occlusion] Hook thread exited: {ex.Message}");
        }
        finally
        {
            UnhookCapturedHandles(
                foregroundHook,
                minimizeHook,
                objectVisibilityHook,
                locationHook,
                cloakHook);

            lock (_hookSync)
            {
                if (ReferenceEquals(_hookThread, Thread.CurrentThread))
                {
                    _hookThread = null;
                    _hookThreadId = 0;
                }
            }
        }
    }

    public void RefreshNow()
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(RefreshNow);
            return;
        }

        Interlocked.Exchange(ref _debouncePending, 0);
        _debounceTimer?.Stop();
        EvaluateAndPublish();
        PublishDesktopLayerSignal();
    }

    /// <summary>
    /// Self-heal entry point (#685): discards trust in the accumulated event
    /// stream and re-derives the occluded set from a full live snapshot, then
    /// schedules one short confirmation pass. Also restarts a dead hook thread.
    /// Call after lifecycle edges where WinEvents may have been dropped
    /// (session unlock, display power-on, display topology change).
    /// </summary>
    public void ReconcileNow(string reason)
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(() => ReconcileNow(reason));
            return;
        }

        if (!_started || _paused)
        {
            return;
        }

        App.LogVerbose($"[Occlusion] Reconcile requested reason={reason}");
        _safetyNetUnchangedChecks = 0;
        _confirmationPending = true;
        RestartHookThreadIfNeeded(reason);
        RefreshNow();
    }

    private void RestartHookThreadIfNeeded(string reason)
    {
        if (!MonitorOcclusionSelfHealPolicy.ShouldRestartHookThread(
                IsHookThreadRunning,
                _started,
                _paused,
                _disposed))
        {
            return;
        }

        App.Log($"[Occlusion] Hook thread not running; restarting (self-heal reason={reason})");
        EnsureHookThreadStarted();
    }

    private void OnSafetyNetTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_disposed || _paused)
        {
            return;
        }

        RestartHookThreadIfNeeded("safety-net");
        Interlocked.Exchange(ref _debouncePending, 0);
        _debounceTimer?.Stop();
        EvaluateAndPublish(fromSafetyNet: true);
    }

    private void ArmSafetyNetOnUiThread()
    {
        if (_safetyNetTimer is null)
        {
            return;
        }

        bool confirmation = _confirmationPending;
        _confirmationPending = false;
        if (!MonitorOcclusionSelfHealPolicy.ShouldArmSafetyNet(
                _occludedMonitors.Count,
                confirmation,
                _paused,
                _disposed))
        {
            _safetyNetTimer.Stop();
            return;
        }

        _safetyNetTimer.Stop();
        _safetyNetTimer.Interval = confirmation
            ? MonitorOcclusionSelfHealPolicy.ConfirmationDelay
            : MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(_safetyNetUnchangedChecks);
        _safetyNetTimer.Start();
    }

    private void StopSafetyNetOnUiThread()
    {
        _safetyNetTimer?.Stop();
        _safetyNetUnchangedChecks = 0;
        _confirmationPending = false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnWinEventCallback(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        try
        {
            _ = hWinEventHook;
            _ = dwEventThread;
            _ = dwmsEventTime;

            // Top-level reorder notifications identify the desktop container,
            // not necessarily the particular widget that moved behind Explorer.
            if (eventType == EventObjectReorder)
            {
                if (hwnd != Win32Helper.GetDesktopWindow() || idChild != 0) return;
            }
            else if (eventType >= EventObjectDestroy && (idObject != ObjIdWindow || idChild != 0))
            {
                return;
            }

            // LocationChange fires heavily for hidden/offscreen HWNDs and non-root child controls
            // during normal app scrolling or layout. Only visible root windows can occlude monitors.
            // Never apply live HWND checks to Destroy/Hide/Cloak events where HWND may already be gone.
            if (eventType == EventObjectLocationChange)
            {
                if (hwnd == IntPtr.Zero ||
                    IsWindowVisible(hwnd) == 0 ||
                    Win32Helper.GetAncestor(hwnd, Win32Helper.GA_ROOT) != hwnd)
                {
                    return;
                }
            }

            MonitorOcclusionTracker? instance = Volatile.Read(ref s_activeInstance);
            if (instance is null || instance._paused || instance._disposed)
            {
                return;
            }

            if (eventType is EventSystemForeground or EventSystemMinimizeStart or
                EventSystemMinimizeEnd or EventObjectReorder or EventObjectUncloaked)
            {
                Interlocked.Exchange(ref instance._desktopLayerSignalPending, 1);
            }

            if (eventType == EventSystemForeground)
            {
                instance.ScheduleForegroundChangedNotification();
            }
            else if (eventType == EventSystemMinimizeStart && instance.WindowMinimizing is not null)
            {
                // Start the desktop material before the trailing visibility
                // check without enumerating windows on the hook thread.
                instance._dispatcherQueue.TryEnqueue(() =>
                {
                    if (!instance._disposed && !instance._paused && instance._occludedMonitors.Count != 0)
                        instance.WindowMinimizing?.Invoke();
                });
            }

            instance.ScheduleDebouncedEvaluation();
        }
        catch
        {
        }
    }

    private void ScheduleForegroundChangedNotification()
    {
        if (_disposed || _paused || ForegroundWindowChanged is null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _foregroundSyncPending, 1, 0) != 0)
        {
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _foregroundSyncPending, 0);
                if (!_disposed && !_paused)
                {
                    ForegroundWindowChanged?.Invoke();
                }
            }))
        {
            Interlocked.Exchange(ref _foregroundSyncPending, 0);
        }
    }

    private void ScheduleDebouncedEvaluation()
    {
        if (_disposed || _paused)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _debouncePending, 1, 0) != 0)
        {
            return;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            ArmDebounceTimerOnUiThread();
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(ArmDebounceTimerOnUiThread))
        {
            Interlocked.Exchange(ref _debouncePending, 0);
        }
    }

    private void ArmDebounceTimerOnUiThread()
    {
        if (_disposed || _paused || _debounceTimer is null)
        {
            Interlocked.Exchange(ref _debouncePending, 0);
            return;
        }

        _debounceTimer.Stop();
        _debounceTimer.Interval = _debounceInterval;
        _debounceTimer.Start();
    }

    private void OnDebounceTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        Interlocked.Exchange(ref _debouncePending, 0);
        if (_disposed || _paused)
        {
            return;
        }

        EvaluateAndPublish();
        PublishDesktopLayerSignal();
    }

    private void PublishDesktopLayerSignal()
    {
        if (Interlocked.Exchange(ref _desktopLayerSignalPending, 0) != 0)
        {
            DesktopLayerEventsSettled?.Invoke();
        }
    }

    private void EvaluateAndPublish(bool fromSafetyNet = false)
    {
        HashSet<IntPtr> nextOccluded = CaptureCurrentOccludedMonitors();
        if (_occludedMonitors.SetEquals(nextOccluded))
        {
            if (fromSafetyNet)
            {
                _safetyNetUnchangedChecks++;
            }

            ArmSafetyNetOnUiThread();
            return;
        }

        if (fromSafetyNet)
        {
            // The event stream missed a transition; the snapshot is authoritative.
            App.Log(
                $"[Occlusion] Self-heal corrected stale occlusion state " +
                $"previous={_occludedMonitors.Count} current={nextOccluded.Count}");
        }

        _occludedMonitors = nextOccluded;
        _safetyNetUnchangedChecks = 0;
        ArmSafetyNetOnUiThread();
        OccludedMonitorsChanged?.Invoke(nextOccluded);
    }

    private HashSet<IntPtr> CaptureCurrentOccludedMonitors()
    {
        IntPtr foregroundHwnd = Win32Helper.GetForegroundWindow();
        bool isForegroundDeskBox = false;
        IntPtr foregroundMonitor = IntPtr.Zero;

        if (foregroundHwnd != IntPtr.Zero)
        {
            IntPtr foregroundRoot = Win32Helper.GetAncestor(foregroundHwnd, Win32Helper.GA_ROOT);
            if (foregroundRoot == IntPtr.Zero)
            {
                foregroundRoot = foregroundHwnd;
            }

            isForegroundDeskBox = _isDeskBoxWindow(foregroundHwnd) || _isDeskBoxWindow(foregroundRoot);
            if (isForegroundDeskBox)
            {
                return [];
            }

            char* fgClassBuffer = stackalloc char[128];
            int fgClassLength = GetClassNameW(foregroundRoot, fgClassBuffer, 128);
            ReadOnlySpan<char> fgClassSpan = fgClassLength > 0
                ? new ReadOnlySpan<char>(fgClassBuffer, fgClassLength)
                : ReadOnlySpan<char>.Empty;
            if (IsDesktopShellClassNameSpan(fgClassSpan))
            {
                return [];
            }

            foregroundMonitor = MonitorFromWindow(foregroundRoot, MonitorDefaultToNull);
        }

        Dictionary<IntPtr, MonitorBounds> monitors = _monitorsScratch;
        List<WindowOcclusionCandidate> candidates = _candidatesScratch;
        monitors.Clear();
        candidates.Clear();

        GCHandle handle = GCHandle.Alloc(_enumContext);
        try
        {
            EnumWindows(&EnumTopLevelWindowCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        bool isFullscreenActive = Win32Helper.IsExclusiveFullscreenOrPresentationActive();
        if (isFullscreenActive && foregroundMonitor != IntPtr.Zero && !monitors.ContainsKey(foregroundMonitor))
        {
            if (TryGetMonitorBounds(foregroundMonitor, out MonitorBounds fgBounds))
            {
                monitors[foregroundMonitor] = fgBounds;
            }
        }

        return EvaluateOccludedMonitors(
            monitors,
            candidates,
            string.Empty,
            isForegroundDeskBox,
            isFullscreenActive,
            foregroundMonitor);
    }

    private sealed class EnumContext(
        MonitorOcclusionTracker owner,
        Dictionary<IntPtr, MonitorBounds> monitors,
        List<WindowOcclusionCandidate> candidates)
    {
        public readonly MonitorOcclusionTracker Owner = owner;
        public readonly Dictionary<IntPtr, MonitorBounds> Monitors = monitors;
        public readonly List<WindowOcclusionCandidate> Candidates = candidates;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumTopLevelWindowCallback(IntPtr hwnd, IntPtr lParam)
    {
        try
        {
            return EnumTopLevelWindowCallbackCore(hwnd, lParam);
        }
        catch
        {
            return 1;
        }
    }

    private static int EnumTopLevelWindowCallbackCore(IntPtr hwnd, IntPtr lParam)
    {
        if (hwnd == IntPtr.Zero || lParam == IntPtr.Zero)
        {
            return 1;
        }

        if (IsWindowVisible(hwnd) == 0 || IsIconic(hwnd) != 0)
        {
            return 1;
        }

        var context = (EnumContext?)GCHandle.FromIntPtr(lParam).Target;
        if (context is null)
        {
            return 0;
        }

        if (IsWindowCloaked(hwnd))
        {
            return 1;
        }

        long exStyle = GetWindowExtendedStyle(hwnd);
        if ((exStyle & WsExTransparent) != 0)
        {
            return 1;
        }

        if (DesktopToastHudService.Shared.ActiveHudWindowHandle == hwnd)
        {
            return 1;
        }

        bool isDeskBoxWindow = context.Owner._isDeskBoxWindow(hwnd);
        if (!isDeskBoxWindow && (exStyle & WsExLayered) != 0 &&
            GetLayeredWindowAttributes(hwnd, out _, out byte layeredAlpha, out uint layeredFlags) != 0 &&
            (layeredFlags & LwaAlpha) != 0 &&
            layeredAlpha <= 16)
        {
            return 1;
        }

        bool isToolOverlay =
            !isDeskBoxWindow &&
            (((exStyle & WsExToolWindow) != 0 && (exStyle & WsExAppWindow) == 0) ||
             ((exStyle & WsExNoActivate) != 0 && (exStyle & WsExAppWindow) == 0));
        if (isToolOverlay)
        {
            return 1;
        }

        if (!isDeskBoxWindow)
        {
            char* classBuffer = stackalloc char[128];
            int classLength = GetClassNameW(hwnd, classBuffer, 128);
            ReadOnlySpan<char> classSpan = classLength > 0
                ? new ReadOnlySpan<char>(classBuffer, classLength)
                : ReadOnlySpan<char>.Empty;
            if (IsExcludedShellClassNameSpan(classSpan))
            {
                return 1;
            }
        }

        if (!TryGetWindowBounds(hwnd, out NativeRect rect))
        {
            return 1;
        }

        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        {
            return 1;
        }

        IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNull);
        if (hMonitor == IntPtr.Zero)
        {
            return 1;
        }

        if (!context.Monitors.ContainsKey(hMonitor))
        {
            if (!TryGetMonitorBounds(hMonitor, out MonitorBounds monitorBounds))
            {
                return 1;
            }

            context.Monitors[hMonitor] = monitorBounds;
        }

        context.Candidates.Add(new WindowOcclusionCandidate(
            hwnd,
            hMonitor,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            IsZoomed: IsZoomed(hwnd) != 0,
            IsDeskBoxWindow: isDeskBoxWindow,
            IsToolOverlay: false,
            string.Empty,
            rect.Left,
            rect.Top,
            rect.Right,
            rect.Bottom));
        return 1;
    }

    internal static HashSet<IntPtr> EvaluateOccludedMonitors(
        IReadOnlyDictionary<IntPtr, MonitorBounds> monitors,
        IReadOnlyList<WindowOcclusionCandidate> candidates,
        string? foregroundClassName,
        bool isForegroundDeskBoxWindow,
        bool isFullscreenAppActive,
        IntPtr foregroundMonitorHandle)
    {
        if (isForegroundDeskBoxWindow || IsDesktopShellClassName(foregroundClassName))
        {
            return [];
        }

        var occluded = new HashSet<IntPtr>();
        HashSet<IntPtr>? monitorsWithUnoccludedDeskBoxWindow = null;
        if (isFullscreenAppActive && foregroundMonitorHandle != IntPtr.Zero)
        {
            occluded.Add(foregroundMonitorHandle);
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            WindowOcclusionCandidate candidate = candidates[i];
            if (candidate.MonitorHandle == IntPtr.Zero ||
                occluded.Contains(candidate.MonitorHandle))
            {
                continue;
            }

            if (!candidate.IsVisible ||
                candidate.IsMinimized ||
                candidate.IsCloaked ||
                candidate.IsToolOverlay)
            {
                continue;
            }

            if (candidate.IsDeskBoxWindow)
            {
                if (candidate.Right - candidate.Left >= 32 &&
                    candidate.Bottom - candidate.Top >= 24)
                {
                    monitorsWithUnoccludedDeskBoxWindow ??= [];
                    monitorsWithUnoccludedDeskBoxWindow.Add(candidate.MonitorHandle);
                }

                continue;
            }

            if (monitorsWithUnoccludedDeskBoxWindow?.Contains(candidate.MonitorHandle) == true ||
                IsExcludedShellClassName(candidate.ClassName))
            {
                continue;
            }

            if (!monitors.TryGetValue(candidate.MonitorHandle, out MonitorBounds bounds))
            {
                continue;
            }

            if (DoesCandidateOccludeMonitor(candidate, bounds))
            {
                occluded.Add(candidate.MonitorHandle);
            }
        }

        return occluded;
    }

    internal static bool DoesCandidateOccludeMonitor(
        WindowOcclusionCandidate candidate,
        MonitorBounds bounds)
    {
        long monitorArea = bounds.MonitorArea;
        if (candidate.IsZoomed)
        {
            if (monitorArea <= 0)
            {
                return true;
            }

            long zoomedIntersection = ComputeIntersectionArea(
                candidate.Left,
                candidate.Top,
                candidate.Right,
                candidate.Bottom,
                bounds.MonitorLeft,
                bounds.MonitorTop,
                bounds.MonitorRight,
                bounds.MonitorBottom);
            if (zoomedIntersection * 2 >= monitorArea)
            {
                return true;
            }
        }

        long workArea = bounds.WorkArea;
        if (workArea > 0)
        {
            long workIntersection = ComputeIntersectionArea(
                candidate.Left,
                candidate.Top,
                candidate.Right,
                candidate.Bottom,
                bounds.WorkLeft,
                bounds.WorkTop,
                bounds.WorkRight,
                bounds.WorkBottom);
            if (workIntersection >= (long)Math.Ceiling(workArea * WorkAreaCoverageThreshold))
            {
                return true;
            }
        }

        if (monitorArea > 0)
        {
            long monitorIntersection = ComputeIntersectionArea(
                candidate.Left,
                candidate.Top,
                candidate.Right,
                candidate.Bottom,
                bounds.MonitorLeft,
                bounds.MonitorTop,
                bounds.MonitorRight,
                bounds.MonitorBottom);
            if (monitorIntersection >= (long)Math.Ceiling(monitorArea * WorkAreaCoverageThreshold))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsDesktopShellClassName(string? className) =>
        className is not null && IsDesktopShellClassNameSpan(className.AsSpan());

    internal static bool IsExcludedShellClassName(string? className) =>
        className is not null && IsExcludedShellClassNameSpan(className.AsSpan());

    private static bool IsDesktopShellClassNameSpan(ReadOnlySpan<char> className) =>
        className.SequenceEqual("Progman") ||
        className.SequenceEqual("WorkerW") ||
        className.SequenceEqual("#32768") ||
        className.SequenceEqual("XamlExplorerHostIslandWindow");

    private static bool IsExcludedShellClassNameSpan(ReadOnlySpan<char> className) =>
        IsDesktopShellClassNameSpan(className) ||
        className.SequenceEqual("Shell_TrayWnd") ||
        className.SequenceEqual("Shell_SecondaryTrayWnd") ||
        className.SequenceEqual("NotifyIconOverflowWindow") ||
        className.SequenceEqual("Windows.UI.Core.CoreWindow") ||
        className.SequenceEqual("XamlExplorerHostIslandWindow");

    private static long ComputeIntersectionArea(
        int leftA,
        int topA,
        int rightA,
        int bottomA,
        int leftB,
        int topB,
        int rightB,
        int bottomB)
    {
        int left = Math.Max(leftA, leftB);
        int top = Math.Max(topA, topB);
        int right = Math.Min(rightA, rightB);
        int bottom = Math.Min(bottomA, bottomB);
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        return (long)(right - left) * (bottom - top);
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        int cloaked = 0;
        int hr = DwmGetWindowAttribute(hwnd, DwmwaCloaked, &cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    private static bool TryGetWindowBounds(IntPtr hwnd, out NativeRect rect)
    {
        NativeRect frameRect = default;
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, &frameRect, sizeof(NativeRect)) == 0 &&
            frameRect.Right > frameRect.Left &&
            frameRect.Bottom > frameRect.Top)
        {
            rect = frameRect;
            return true;
        }

        return GetWindowRect(hwnd, out rect) != 0;
    }

    private static bool TryGetMonitorBounds(IntPtr hMonitor, out MonitorBounds bounds)
    {
        var info = new NativeMonitorInfo
        {
            CbSize = (uint)sizeof(NativeMonitorInfo)
        };
        if (GetMonitorInfoW(hMonitor, &info) == 0)
        {
            bounds = default;
            return false;
        }

        bounds = new MonitorBounds(
            hMonitor,
            info.Monitor.Left,
            info.Monitor.Top,
            info.Monitor.Right,
            info.Monitor.Bottom,
            info.Work.Left,
            info.Work.Top,
            info.Work.Right,
            info.Work.Bottom);
        return true;
    }

    private static string ReadWindowClassName(IntPtr hwnd)
    {
        char* buffer = stackalloc char[128];
        int length = GetClassNameW(hwnd, buffer, 128);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    private static long GetWindowExtendedStyle(IntPtr hwnd) =>
        IntPtr.Size == 8
            ? GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64()
            : GetWindowLongW(hwnd, GwlExStyle);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _paused = true;
        Interlocked.CompareExchange(ref s_activeInstance, null, this);
        Interlocked.Exchange(ref _debouncePending, 0);
        Interlocked.Exchange(ref _foregroundSyncPending, 0);

        StopHookThread();
        DispatcherQueueTimer? timer = Interlocked.Exchange(ref _debounceTimer, null);
        DispatcherQueueTimer? safetyNetTimer = Interlocked.Exchange(ref _safetyNetTimer, null);

        if (_dispatcherQueue.HasThreadAccess)
        {
            if (timer is not null)
            {
                timer.Stop();
                timer.Tick -= OnDebounceTimerTick;
            }

            if (safetyNetTimer is not null)
            {
                safetyNetTimer.Stop();
                safetyNetTimer.Tick -= OnSafetyNetTimerTick;
            }
        }
        else
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (timer is not null)
                {
                    timer.Stop();
                    timer.Tick -= OnDebounceTimerTick;
                }

                if (safetyNetTimer is not null)
                {
                    safetyNetTimer.Stop();
                    safetyNetTimer.Tick -= OnSafetyNetTimerTick;
                }
            });
        }

        _occludedMonitors = [];
    }

    private static void UnhookCapturedHandles(
        IntPtr foregroundHook,
        IntPtr minimizeHook,
        IntPtr objectVisibilityHook,
        IntPtr locationHook,
        IntPtr cloakHook)
    {
        if (foregroundHook != IntPtr.Zero) _ = UnhookWinEvent(foregroundHook);
        if (minimizeHook != IntPtr.Zero) _ = UnhookWinEvent(minimizeHook);
        if (objectVisibilityHook != IntPtr.Zero) _ = UnhookWinEvent(objectVisibilityHook);
        if (locationHook != IntPtr.Zero) _ = UnhookWinEvent(locationHook);
        if (cloakHook != IntPtr.Zero) _ = UnhookWinEvent(cloakHook);
    }

    internal readonly record struct MonitorBounds(
        IntPtr MonitorHandle,
        int MonitorLeft,
        int MonitorTop,
        int MonitorRight,
        int MonitorBottom,
        int WorkLeft,
        int WorkTop,
        int WorkRight,
        int WorkBottom)
    {
        public long MonitorArea =>
            Math.Max(0L, (long)(MonitorRight - MonitorLeft)) *
            Math.Max(0L, (long)(MonitorBottom - MonitorTop));

        public long WorkArea =>
            Math.Max(0L, (long)(WorkRight - WorkLeft)) *
            Math.Max(0L, (long)(WorkBottom - WorkTop));
    }

    internal readonly record struct WindowOcclusionCandidate(
        IntPtr WindowHandle,
        IntPtr MonitorHandle,
        bool IsVisible,
        bool IsMinimized,
        bool IsCloaked,
        bool IsZoomed,
        bool IsDeskBoxWindow,
        bool IsToolOverlay,
        string ClassName,
        int Left,
        int Top,
        int Right,
        int Bottom);
}

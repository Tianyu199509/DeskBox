// Copyright (c) DeskBox. All rights reserved.

using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed class DesktopDoubleClickActivationService : IDisposable, IHookHealthProbeTarget
{
    private const int StartupTimeoutMilliseconds = 1500;
    private const int StopTimeoutMilliseconds = 500;
    private const uint MouseInjectedFlag = 0x00000001;
    private static readonly IntPtr CanaryEventTag = new(0x4442574D);
    private const int SystemMetricDoubleClickWidth = 36;
    private const int SystemMetricDoubleClickHeight = 37;
    private const int MaximumQueuedMouseDowns = 16;

    private readonly object _sync = new();
    private readonly object _stateMachineSync = new();
    private readonly SettingsService _settingsService;
    private readonly Func<DesktopDoubleClickSequence, Task> _invokeAsync;
    private readonly Action<Win32Helper.POINT>? _onBlankDesktopMouseDown;
    private readonly Win32Helper.LowLevelMouseProc _mouseHookProc;
    private readonly DesktopDoubleClickStateMachine _stateMachine;
    private readonly ConcurrentQueue<QueuedMouseDown> _queuedMouseDowns = new();
    private readonly bool _diagnosticsEnabled;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hookHandle;
    private ShortcutNativeModule? _nativeHookModule;
    private AutoResetEvent? _nativeSignalEvent;
    private RegisteredWaitHandle? _nativeWaitHandle;
    private bool _nativeHookActive;
    private bool _uiAccessHookActive;
    private int _startupError;
    private long _lifecycleGeneration;
    private long _triggerCount;
    private long _dispatchFailureCount;
    private long _mouseDownCount;
    private long _injectedMouseDownCount;
    private long _blankMouseDownCount;
    private long _droppedMouseDownCount;
    private long _lastCallbackTicks;
    private long _probeCount;
    private long _probeFailureCount;
    private int _queuedMouseDownCount;
    private int _inputDrainScheduled;
    private bool _disposed;

    internal DesktopDoubleClickActivationService(
        SettingsService settingsService,
        Func<DesktopDoubleClickSequence, Task> invokeAsync,
        Action<Win32Helper.POINT>? onBlankDesktopMouseDown = null)
    {
        _settingsService = settingsService;
        _invokeAsync = invokeAsync;
        _onBlankDesktopMouseDown = onBlankDesktopMouseDown;
        _mouseHookProc = MouseHookProc;
        _diagnosticsEnabled = string.Equals(
            Environment.GetEnvironmentVariable("DESKBOX_DESKTOP_DOUBLE_CLICK_DIAGNOSTICS"),
            "1",
            StringComparison.Ordinal);
        _stateMachine = new DesktopDoubleClickStateMachine(
            Win32Helper.GetDoubleClickTime(),
            Win32Helper.GetSystemMetrics(SystemMetricDoubleClickWidth),
            Win32Helper.GetSystemMetrics(SystemMetricDoubleClickHeight));
    }

    public bool IsActive
    {
        get
        {
            ShortcutNativeModule? nativeModule;
            bool nativeActive;
            bool uiAccessActive;
            IntPtr hookHandle;
            Thread? thread;
            lock (_sync)
            {
                nativeActive = _nativeHookActive;
                uiAccessActive = _uiAccessHookActive;
                nativeModule = _nativeHookModule;
                hookHandle = _hookHandle;
                thread = _thread;
            }

            if (uiAccessActive)
            {
                return UIAccessRelayService.IsRelayActive;
            }

            if (nativeActive && nativeModule is not null)
            {
                InputHookNativeCallResult status =
                    nativeModule.QueryAndDrainMouseLowLevelHook(Span<InputHookNativeMouseSample>.Empty);
                UpdateNativeCallbackTicks(status.LastCallbackTicks);
                return status.Success && status.IsActive;
            }

            return hookHandle != IntPtr.Zero && thread?.IsAlive == true;
        }
    }

    public int LastErrorCode { get; private set; }
    public long TriggerCount => Interlocked.Read(ref _triggerCount);
    public long DispatchFailureCount => Interlocked.Read(ref _dispatchFailureCount);
    public long ProbeCount => Interlocked.Read(ref _probeCount);
    public long ProbeFailureCount => Interlocked.Read(ref _probeFailureCount);

    /// <summary>
    /// Environment.TickCount64 of the most recent hook-callback invocation,
    /// or 0 if the hook has never been called. Windows silently removes
    /// low-level hooks after repeated delivery timeouts, so callback delivery
    /// is the only observable proof of liveness.
    /// </summary>
    internal long LastCallbackTicks
    {
        get
        {
            RefreshNativeCallbackTicksIfActive();
            return Volatile.Read(ref _lastCallbackTicks);
        }
    }

    /// <summary>
    /// Injects a tagged zero-net-movement mouse nudge and waits briefly for
    /// the hook to echo it. False means the callback path is dead (silently
    /// removed or starved). When SendInput itself is rejected by Windows
    /// (UIPI, fullscreen game, lock screen, or secure desktop), no canary was
    /// delivered to the input stream, so the hook must not be falsely torn down.
    /// </summary>
    internal async Task<bool> ProbeAliveAsync(int echoWaitMilliseconds)
    {
        if (!IsActive)
        {
            return false;
        }

        Interlocked.Increment(ref _probeCount);
        long before = LastCallbackTicks;
        if (!Win32Helper.TrySendTaggedMouseMoveNudge(CanaryEventTag, out int injectError))
        {
            LastErrorCode = injectError;
            Interlocked.Increment(ref _probeFailureCount);
            return true;
        }

        await Task.Delay(echoWaitMilliseconds).ConfigureAwait(false);
        if (LastCallbackTicks != before)
        {
            return true;
        }

        Interlocked.Increment(ref _probeFailureCount);
        return false;
    }

    string IHookHealthProbeTarget.ProbeName => "desktop-double-click";

    bool IHookHealthProbeTarget.HookProbeWanted =>
        !_uiAccessHookActive && _settingsService.Settings.DesktopDoubleClickEnabled && !_disposed;

    bool IHookHealthProbeTarget.HookConfirmedDead => !IsActive;

    long IHookHealthProbeTarget.LastHookCallbackTicks => LastCallbackTicks;

    Task<bool> IHookHealthProbeTarget.ProbeHookAliveAsync(int echoWaitMilliseconds) =>
        ProbeAliveAsync(echoWaitMilliseconds);

    void IHookHealthProbeTarget.RecoverHook() => RefreshRegistration();

    public bool TrySetEnabled(bool enabled, out int errorCode)
    {
        errorCode = 0;
        bool previous = _settingsService.Settings.DesktopDoubleClickEnabled;
        if (previous == enabled)
        {
            if (!enabled || IsActive || TryStart(out errorCode))
            {
                return true;
            }

            return false;
        }

        _settingsService.MutateGraphUnderLock(() => _settingsService.Settings.Core.DesktopDoubleClickEnabled = enabled);
        if (enabled && !TryStart(out errorCode))
        {
            _settingsService.MutateGraphUnderLock(() => _settingsService.Settings.Core.DesktopDoubleClickEnabled = previous);
            return false;
        }

        if (!enabled)
        {
            Stop();
        }

        _settingsService.SaveDebounced();
        return true;
    }

    public void RefreshRegistration()
    {
        UIAccessRelayService? relay = UIAccessRelayService.Current;
        relay?.OnLifecycleRecoveryRequested();

        if (!_settingsService.Settings.DesktopDoubleClickEnabled)
        {
            Stop();
            return;
        }

        bool alreadyRelayed;
        lock (_sync)
        {
            alreadyRelayed = !_disposed && _uiAccessHookActive;
        }

        if (alreadyRelayed && relay is { IsActive: true })
        {
            return;
        }

        Stop();
        if (!TryStart(out int errorCode))
        {
            App.Log($"[DesktopDoubleClick] Hook registration failed error={errorCode}");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private bool TryStart(out int errorCode)
    {
        errorCode = 0;
        Stop();

        if (!IsNativeInputHookDisabledByEnvironment() &&
            UIAccessRelayService.Current is { IsActive: true } relay &&
            relay.TrySetDesktopDoubleClickEnabled(true, OnRelayedMouseDown, out int relayError))
        {
            bool registered = false;
            lock (_sync)
            {
                if (!_disposed)
                {
                    _lifecycleGeneration++;
                    _uiAccessHookActive = true;
                    LastErrorCode = 0;
                    registered = true;
                }
            }

            if (registered)
            {
                App.Log("[DesktopDoubleClick] Hook registered via UIAccess relay");
                return true;
            }

            _ = relay.TrySetDesktopDoubleClickEnabled(false, null, out _);
        }

        if (!IsNativeInputHookDisabledByEnvironment() &&
            TryStartNativeHook(out int nativeError))
        {
            return true;
        }

        var ready = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread;
        long generation;
        lock (_sync)
        {
            if (_disposed)
            {
                errorCode = 1400;
                return false;
            }

            _startupError = 0;
            LastErrorCode = 0;
            generation = ++_lifecycleGeneration;
            thread = new Thread(() => HookThreadMain(ready, generation))
            {
                IsBackground = true,
                Name = "DeskBox.DesktopDoubleClickHook"
            };
            _thread = thread;
        }

        thread.Start();
        if (!ready.Task.Wait(StartupTimeoutMilliseconds))
        {
            errorCode = 1460;
            LastErrorCode = errorCode;
            Stop();
            return false;
        }

        lock (_sync)
        {
            if (_hookHandle != IntPtr.Zero && _thread?.IsAlive == true)
            {
                App.Log("[DesktopDoubleClick] Hook registered");
                return true;
            }

            errorCode = _startupError == 0 ? 1400 : _startupError;
            LastErrorCode = errorCode;
        }

        Stop();
        return false;
    }

    private void Stop()
    {
        Thread? thread;
        uint threadId;
        IntPtr hookHandle;
        ShortcutNativeModule? nativeModule;
        AutoResetEvent? nativeSignalEvent;
        RegisteredWaitHandle? nativeWaitHandle;
        bool hadNativeHook;
        bool hadUIAccessHook;
        lock (_sync)
        {
            _lifecycleGeneration++;
            thread = _thread;
            threadId = _threadId;
            hookHandle = _hookHandle;
            nativeModule = _nativeHookModule;
            nativeSignalEvent = _nativeSignalEvent;
            nativeWaitHandle = _nativeWaitHandle;
            hadNativeHook = _nativeHookActive;
            hadUIAccessHook = _uiAccessHookActive;
            _nativeHookModule = null;
            _nativeSignalEvent = null;
            _nativeWaitHandle = null;
            _nativeHookActive = false;
            _uiAccessHookActive = false;
        }

        if (hadUIAccessHook && UIAccessRelayService.Current is { IsActive: true } activeRelay)
        {
            _ = activeRelay.TrySetDesktopDoubleClickEnabled(false, null, out _);
        }

        if (nativeWaitHandle is not null)
        {
            try
            {
                nativeWaitHandle.Unregister(null);
            }
            catch
            {
            }
        }

        if (hadNativeHook && nativeModule is not null)
        {
            _ = nativeModule.StopMouseLowLevelHook();
        }

        nativeSignalEvent?.Dispose();

        if (thread is null)
        {
            ResetInputState();
            return;
        }

        if (threadId != 0)
        {
            Win32Helper.PostThreadMessage(
                threadId,
                Win32Helper.WM_QUIT,
                UIntPtr.Zero,
                IntPtr.Zero);
        }

        if (thread != Thread.CurrentThread && !thread.Join(StopTimeoutMilliseconds))
        {
            if (hookHandle != IntPtr.Zero)
            {
                Win32Helper.UnhookWindowsHookEx(hookHandle);
            }

            if (threadId != 0)
            {
                Win32Helper.PostThreadMessage(
                    threadId,
                    Win32Helper.WM_QUIT,
                    UIntPtr.Zero,
                    IntPtr.Zero);
            }

            thread.Join(150);
        }

        lock (_sync)
        {
            if (ReferenceEquals(_thread, thread) && !thread.IsAlive)
            {
                _thread = null;
                _threadId = 0;
                Volatile.Write(ref _hookHandle, IntPtr.Zero);
            }
        }

        ResetInputState();
    }

    private void HookThreadMain(TaskCompletionSource<bool> ready, long generation)
    {
        IntPtr installedHook = IntPtr.Zero;
        try
        {
            // Low-level hook callbacks are delivered as a message to this
            // thread; whenever it is not scheduled in time
            // (LowLevelHooksTimeout, capped at 1000ms by the system) Windows
            // silently removes the hook. AboveNormal keeps this pump ahead of
            // ordinary work under transient CPU pressure without starving
            // time-critical system work — feedback 445/450/502 showed the
            // default Normal priority being starved often enough to lose the
            // hook dozens of times per day.
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            lock (_sync)
            {
                if (_disposed || generation != _lifecycleGeneration)
                {
                    ready.TrySetResult(true);
                    return;
                }
            }

            uint threadId = Win32Helper.GetCurrentThreadId();
            Win32Helper.PeekMessage(
                out _,
                IntPtr.Zero,
                0,
                0,
                Win32Helper.PM_NOREMOVE);
            installedHook = Win32Helper.SetWindowsMouseHookEx(
                Win32Helper.WH_MOUSE_LL,
                _mouseHookProc,
                Win32Helper.GetModuleHandle(null),
                0);
            int startupError = installedHook == IntPtr.Zero
                ? Marshal.GetLastWin32Error()
                : 0;

            bool cancelled;
            lock (_sync)
            {
                cancelled = _disposed || generation != _lifecycleGeneration;
                if (!cancelled)
                {
                    _threadId = threadId;
                    Volatile.Write(ref _hookHandle, installedHook);
                    _startupError = startupError;
                    LastErrorCode = startupError;
                }
            }

            ready.TrySetResult(true);
            if (installedHook == IntPtr.Zero || cancelled)
            {
                return;
            }

            while (Win32Helper.GetMessage(out Win32Helper.MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                Win32Helper.TranslateMessage(in message);
                Win32Helper.DispatchMessage(in message);
            }
        }
        catch (Exception ex)
        {
            int error = Marshal.GetHRForException(ex);
            lock (_sync)
            {
                _startupError = error;
                LastErrorCode = error;
            }
            ready.TrySetResult(true);
            App.Log($"[DesktopDoubleClick] Hook thread failed: {ex}");
        }
        finally
        {
            if (installedHook != IntPtr.Zero)
            {
                Win32Helper.UnhookWindowsHookEx(installedHook);
            }

            lock (_sync)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                {
                    _thread = null;
                    _threadId = 0;
                    Volatile.Write(ref _hookHandle, IntPtr.Zero);
                }
            }
            ResetInputState(generation);
            ready.TrySetResult(true);
        }
    }

    private void OnRelayedMouseDown(int x, int y, uint time, uint flags)
    {
        Volatile.Write(ref _lastCallbackTicks, Environment.TickCount64);
        long generation;
        lock (_sync)
        {
            if (!_uiAccessHookActive || _disposed)
            {
                return;
            }

            generation = _lifecycleGeneration;
        }

        var data = new Win32Helper.MSLLHOOKSTRUCT
        {
            pt = new Win32Helper.POINT { X = x, Y = y },
            time = time,
            flags = flags,
        };
        long receivedCount = Interlocked.Increment(ref _mouseDownCount);
        bool isInjected = (flags & MouseInjectedFlag) != 0;
        if (isInjected)
        {
            Interlocked.Increment(ref _injectedMouseDownCount);
        }

        QueueMouseDownForValidation(new QueuedMouseDown(
            generation,
            receivedCount,
            data,
            isInjected));
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Any delivered callback proves the hook is still installed — Windows
        // removes timed-out low-level hooks without notification.
        Volatile.Write(ref _lastCallbackTicks, Environment.TickCount64);
        if (nCode < 0 || lParam == IntPtr.Zero || wParam != (IntPtr)Win32Helper.WM_LBUTTONDOWN)
        {
            return Win32Helper.CallNextHookEx(Volatile.Read(ref _hookHandle), nCode, wParam, lParam);
        }

        IntPtr hookHandle;
        long generation;
        lock (_sync)
        {
            hookHandle = _hookHandle;
            generation = _lifecycleGeneration;
        }

        Win32Helper.MSLLHOOKSTRUCT data;
        unsafe
        {
            data = *(Win32Helper.MSLLHOOKSTRUCT*)lParam;
        }
        long receivedCount = Interlocked.Increment(ref _mouseDownCount);
        // Do not blanket-reject LLMHF_INJECTED: precision touchpads,
        // accessibility tools and remote-control software may legitimately set it.
        bool isInjected = (data.flags & MouseInjectedFlag) != 0;
        if (isInjected)
        {
            Interlocked.Increment(ref _injectedMouseDownCount);
        }

        QueueMouseDownForValidation(new QueuedMouseDown(
            generation,
            receivedCount,
            data,
            isInjected));
        return Win32Helper.CallNextHookEx(hookHandle, nCode, wParam, lParam);
    }

    private void QueueMouseDownForValidation(QueuedMouseDown sample)
    {
        int queuedCount = Interlocked.Increment(ref _queuedMouseDownCount);
        if (queuedCount > MaximumQueuedMouseDowns)
        {
            Interlocked.Decrement(ref _queuedMouseDownCount);
            Interlocked.Increment(ref _droppedMouseDownCount);
            return;
        }

        _queuedMouseDowns.Enqueue(sample);
        ScheduleInputDrain();
    }

    private void ScheduleInputDrain()
    {
        if (Interlocked.Exchange(ref _inputDrainScheduled, 1) != 0)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static service => service.DrainQueuedMouseDowns(),
            this,
            preferLocal: false);
    }

    private void DrainQueuedMouseDowns()
    {
        try
        {
            while (_queuedMouseDowns.TryDequeue(out QueuedMouseDown sample))
            {
                Interlocked.Decrement(ref _queuedMouseDownCount);
                ProcessQueuedMouseDown(sample);
            }
        }
        finally
        {
            Volatile.Write(ref _inputDrainScheduled, 0);
            if (!_queuedMouseDowns.IsEmpty)
            {
                ScheduleInputDrain();
            }
        }
    }

    private void ProcessQueuedMouseDown(QueuedMouseDown sample)
    {
        if (!IsGenerationActive(sample.Generation))
        {
            return;
        }

        // Explorer's list-view hit test may perform cross-process memory IO and
        // wait for Explorer. It must never run inside LowLevelMouseProc because
        // Windows serializes that callback with the global input path.
        bool isDesktopBlank = DesktopBlankHitTest.IsBlankDesktopPoint(sample.Data.pt);
        if (!IsGenerationActive(sample.Generation))
        {
            return;
        }

        if (isDesktopBlank)
        {
            Interlocked.Increment(ref _blankMouseDownCount);
            if (!sample.IsInjected)
            {
                _onBlankDesktopMouseDown?.Invoke(sample.Data.pt);
            }
        }

        bool matched;
        DesktopDoubleClickSequence sequence;
        lock (_stateMachineSync)
        {
            matched = _stateMachine.Process(
                sample.Data.pt.X,
                sample.Data.pt.Y,
                sample.Data.time,
                isDesktopBlank,
                out sequence);
        }

        QueueInputDiagnostic(
            sample.ReceivedCount,
            sample.Data,
            isDesktopBlank,
            matched,
            sample.IsInjected
                ? isDesktopBlank ? "injected-desktop" : "injected-non-desktop"
                : isDesktopBlank ? "desktop" : "non-desktop");
        if (!matched || !IsGenerationActive(sample.Generation))
        {
            return;
        }

        Interlocked.Increment(ref _triggerCount);
        if (!App.UiDispatcherQueue.TryEnqueue(() => _ = InvokeAsync(sequence)))
        {
            Interlocked.Increment(ref _dispatchFailureCount);
        }
    }

    private bool IsGenerationActive(long generation)
    {
        lock (_sync)
        {
            return !_disposed &&
                generation == _lifecycleGeneration &&
                (_uiAccessHookActive || _nativeHookActive || _hookHandle != IntPtr.Zero);
        }
    }

    private bool TryStartNativeHook(out int errorCode)
    {
        errorCode = 0;
        if (!InputHookNativeBackend.TryGetModule(out ShortcutNativeModule? nativeModule) ||
            nativeModule is null)
        {
            return false;
        }

        AutoResetEvent? signalEvent = null;
        RegisteredWaitHandle? waitHandle = null;
        try
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    errorCode = 1400;
                    return false;
                }
            }

            signalEvent = new AutoResetEvent(initialState: false);
            waitHandle = ThreadPool.RegisterWaitForSingleObject(
                signalEvent,
                static (state, _) => ((DesktopDoubleClickActivationService)state!).DrainNativeMouseDowns(),
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);

            InputHookNativeCallResult startResult =
                nativeModule.StartMouseLowLevelHook(signalEvent.SafeWaitHandle.DangerousGetHandle());
            if (!startResult.Success || !startResult.IsActive)
            {
                errorCode = startResult.Win32Error != 0 ? (int)startResult.Win32Error : 1400;
                LastErrorCode = errorCode;
                try
                {
                    waitHandle.Unregister(null);
                }
                catch
                {
                }

                signalEvent.Dispose();
                App.Log($"[DesktopDoubleClick] Native hook start unavailable ({startResult.Failure}: {startResult.Detail}); falling back to managed hook.");
                return false;
            }

            bool cancelled;
            lock (_sync)
            {
                cancelled = _disposed;
                if (!cancelled)
                {
                    _lifecycleGeneration++;
                    _nativeHookModule = nativeModule;
                    _nativeSignalEvent = signalEvent;
                    _nativeWaitHandle = waitHandle;
                    _nativeHookActive = true;
                    _startupError = 0;
                    LastErrorCode = 0;
                }
            }

            if (cancelled)
            {
                _ = nativeModule.StopMouseLowLevelHook();
                try
                {
                    waitHandle.Unregister(null);
                }
                catch
                {
                }

                signalEvent.Dispose();
                errorCode = 1400;
                return false;
            }

            UpdateNativeCallbackTicks(startResult.LastCallbackTicks);
            App.Log("[DesktopDoubleClick] Hook registered (native)");
            return true;
        }
        catch (Exception ex)
        {
            if (waitHandle is not null)
            {
                try
                {
                    waitHandle.Unregister(null);
                }
                catch
                {
                }
            }

            signalEvent?.Dispose();
            errorCode = Marshal.GetHRForException(ex);
            App.Log($"[DesktopDoubleClick] Native hook startup threw ({ex.Message}); falling back to managed hook.");
            return false;
        }
    }

    private void DrainNativeMouseDowns()
    {
        ShortcutNativeModule? nativeModule;
        long generation;
        lock (_sync)
        {
            if (_disposed || !_nativeHookActive || _nativeHookModule is null)
            {
                return;
            }

            nativeModule = _nativeHookModule;
            generation = _lifecycleGeneration;
        }

        Span<InputHookNativeMouseSample> samples = stackalloc InputHookNativeMouseSample[32];
        while (true)
        {
            InputHookNativeCallResult drained = nativeModule.QueryAndDrainMouseLowLevelHook(samples);
            UpdateNativeCallbackTicks(drained.LastCallbackTicks);
            if (!drained.Success || drained.DrainedSampleCount == 0)
            {
                break;
            }

            int count = (int)drained.DrainedSampleCount;
            for (int i = 0; i < count; i++)
            {
                InputHookNativeMouseSample nativeSample = samples[i];
                var data = new Win32Helper.MSLLHOOKSTRUCT
                {
                    pt = new Win32Helper.POINT
                    {
                        X = nativeSample.PtX,
                        Y = nativeSample.PtY
                    },
                    time = nativeSample.EventTime,
                    flags = nativeSample.Flags
                };
                long receivedCount = Interlocked.Increment(ref _mouseDownCount);
                bool isInjected = (data.flags & MouseInjectedFlag) != 0;
                if (isInjected)
                {
                    Interlocked.Increment(ref _injectedMouseDownCount);
                }

                QueueMouseDownForValidation(new QueuedMouseDown(
                    generation,
                    receivedCount,
                    data,
                    isInjected));
            }

            if (count < samples.Length)
            {
                break;
            }
        }
    }

    private void RefreshNativeCallbackTicksIfActive()
    {
        ShortcutNativeModule? nativeModule;
        lock (_sync)
        {
            if (!_nativeHookActive || _nativeHookModule is null)
            {
                return;
            }

            nativeModule = _nativeHookModule;
        }

        InputHookNativeCallResult status =
            nativeModule.QueryAndDrainMouseLowLevelHook(Span<InputHookNativeMouseSample>.Empty);
        if (status.Success)
        {
            UpdateNativeCallbackTicks(status.LastCallbackTicks);
        }
    }

    private void UpdateNativeCallbackTicks(ulong nativeTicks)
    {
        if (nativeTicks != 0)
        {
            Volatile.Write(ref _lastCallbackTicks, unchecked((long)nativeTicks));
        }
    }

    private static bool IsNativeInputHookDisabledByEnvironment()
    {
        string? value = Environment.GetEnvironmentVariable("DESKBOX_DISABLE_NATIVE_INPUT_HOOK");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private void ResetInputState(long? expectedGeneration = null)
    {
        lock (_sync)
        {
            if (expectedGeneration.HasValue &&
                expectedGeneration.Value != _lifecycleGeneration)
            {
                return;
            }

            while (_queuedMouseDowns.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _queuedMouseDownCount);
            }

            lock (_stateMachineSync)
            {
                _stateMachine.Reset();
            }
        }
    }

    private void QueueInputDiagnostic(
        long receivedCount,
        Win32Helper.MSLLHOOKSTRUCT data,
        bool isDesktopBlank,
        bool matched,
        string disposition)
    {
        if (!_diagnosticsEnabled)
        {
            return;
        }

        long injectedCount = Interlocked.Read(ref _injectedMouseDownCount);
        long blankCount = Interlocked.Read(ref _blankMouseDownCount);
        long droppedCount = Interlocked.Read(ref _droppedMouseDownCount);
        _ = App.UiDispatcherQueue.TryEnqueue(() => App.Log(
            $"[DesktopDoubleClick.Input] received={receivedCount} " +
            $"point={data.pt.X},{data.pt.Y} eventTime={data.time} " +
            $"flags=0x{data.flags:X} disposition={disposition} " +
            $"blank={isDesktopBlank} matched={matched} " +
            $"blankCount={blankCount} injectedCount={injectedCount} " +
            $"droppedCount={droppedCount}"));
    }

    private async Task InvokeAsync(DesktopDoubleClickSequence sequence)
    {
        try
        {
            await _invokeAsync(sequence);
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopDoubleClick] Invocation failed: {ex}");
        }
    }

    private readonly record struct QueuedMouseDown(
        long Generation,
        long ReceivedCount,
        Win32Helper.MSLLHOOKSTRUCT Data,
        bool IsInjected);
}

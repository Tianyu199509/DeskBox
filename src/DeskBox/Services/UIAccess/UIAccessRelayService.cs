using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Outbound command primitives sent from <c>DeskBox.exe</c> to <c>DeskBox.UIAccess.exe</c>.
/// Anti-EoP Law 1: Arbitrary virtual-key or text injection commands do NOT exist.
/// </summary>
internal enum UIAccessCommandKind : byte
{
    SyncHotkeys = 0x01,
    SetDesktopDoubleClickEnabled = 0x02,
    TransferForeground = 0x03,
    ExecutePasteChord = 0x04,
    Shutdown = 0x05,
    ForceRehook = 0x06,
}

internal enum UIAccessHotkeySlot : byte
{
    Main = 1,
    Search = 2,
    Clipboard = 3,
}

/// <summary>
/// What an early helper exit means for the recovery path.
/// </summary>
internal enum UIAccessHelperExitKind : byte
{
    /// <summary>Environment or timing accident: retry on the normal cooldown.</summary>
    Retryable = 0,

    /// <summary>The helper's own token carries no UIAccess: retrying cannot change that.</summary>
    PermanentlyUnsupported = 1,
}

internal enum UIAccessReservedHotkeyMode : byte
{
    None = 0,
    WinSpace = 1,
    AltSpace = 2,
    WindowsTap = 3,
    DoubleCtrl = 4,
    DoubleShift = 5,
    DoubleAlt = 6,
    DoubleWin = 7,
    DoubleSpace = 8,
}

/// <summary>
/// Coordinates the optional <c>DeskBox.UIAccess.exe</c> helper process in Direct
/// machine-wide (<c>Program Files</c>) signed installations so global hotkeys,
/// foreground handoff, and <c>Alt+V</c> quick-paste work across elevated windows
/// while keeping <c>DeskBox.exe</c> at <c>asInvoker + uiAccess="false"</c>.
/// </summary>
internal sealed class UIAccessRelayService : IDisposable
{
    internal const uint ProtocolMagic = 0x4442_5541; // "DBUA"
    internal const byte ProtocolVersion = 1;
    internal const int HeaderSize = 8;
    internal const int MaxFramePayloadBytes = 256;
    internal const int SessionTokenBytes = 32;

    private const byte MsgHandshakeHello = 0x80;
    private const byte MsgHandshakeAck = 0x81;
    private const byte MsgSyncHotkeysAck = 0x82;
    private const byte MsgSetDesktopDoubleClickAck = 0x83;
    private const byte MsgBoolAck = 0x84;
    private const byte EvtHotkeyFired = 0xA1;
    private const byte EvtDesktopMouseDown = 0xA2;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;

    private const int HandshakeTimeoutMs = 2500;
    // TryStartAsync is awaited on the sequential startup chain, so this budget is also
    // startup time whenever the helper is launched but never connects. Early exits are
    // resolved by polling (HelperExitPollIntervalMs) instead of waiting the budget out.
    private const int HelperExitPollIntervalMs = 200;

    // Mirrors EXIT_NO_UIACCESS_TOKEN in native/deskbox-uiaccess/src/main.rs. The helper
    // returns it after checking its own token and before touching any pipe, so a process
    // that exits with it has refused for a reason a retry cannot change.
    internal const int HelperExitNoUiAccessToken = 11;
    private const uint StillActive = 259;
    private const int SyncCommandTimeoutMs = 900;
    private const int ForegroundCommandTimeoutMs = 350;
    private const int PasteChordTimeoutMs = 1200;
    internal const long RecoveryRestartCooldownMs = 15_000;
    // Each consecutive failed start doubles the cooldown above, capped here: a helper that
    // keeps refusing is relaunched at most every ten minutes, not on every watchdog heartbeat.
    internal const long RecoveryRestartMaxCooldownMs = 10 * 60_000;
    private const long ForceRehookCoalesceMs = 250;

    private struct SlotRegistrationSpec : IEquatable<SlotRegistrationSpec>
    {
        public bool Enabled;
        public bool Suspended;
        public bool IsReserved;
        public UIAccessReservedHotkeyMode ReservedMode;
        public uint Modifiers;
        public uint VirtualKey;

        public readonly bool Equals(SlotRegistrationSpec other) =>
            Enabled == other.Enabled &&
            Suspended == other.Suspended &&
            IsReserved == other.IsReserved &&
            ReservedMode == other.ReservedMode &&
            Modifiers == other.Modifiers &&
            VirtualKey == other.VirtualKey;

        public override readonly bool Equals(object? obj) =>
            obj is SlotRegistrationSpec other && Equals(other);

        public override readonly int GetHashCode() =>
            HashCode.Combine(Enabled, Suspended, IsReserved, ReservedMode, Modifiers, VirtualKey);
    }

    public static UIAccessRelayService? Current { get; private set; }

    public static bool IsRelayActive => Current?.IsActive == true;

    private readonly string _instanceScope;
    private readonly Action<IntPtr>? _preCaptureClipboardExternalWindow;
    private readonly Action? _onActiveStateChanged;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SlotRegistrationSpec[] _slots = new SlotRegistrationSpec[3];
    private readonly int[] _lastSlotWin32Errors = new int[3];
    private readonly Action<bool>?[] _slotHandlers = new Action<bool>?[3];
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<(byte Kind, byte[] Payload)>> _pendingRequests = new();
    private readonly UIAccessNoResponseCircuitBreaker _noResponseBreaker = new();
    private string? _lastFailureReason;

    /// <summary>
    /// Short machine-shaped tag ("prerequisites:…", "helper-exit:11", "handshake:…") for
    /// the most recent failed start or lost session; null after a clean connect. Surfaces in
    /// the diagnostics bundle because the relay is otherwise only visible in the log.
    /// </summary>
    internal string? LastFailureReason => Volatile.Read(ref _lastFailureReason);

    private void RecordFailure(string? reason) => Volatile.Write(ref _lastFailureReason, reason);

    private Action<int, int, uint, uint>? _mouseDownHandler;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _sessionCts;
    private Task? _readerTask;
    private Task<bool>? _inFlightStartTask;
    private IntPtr _helperProcessHandle;
    private uint _helperPid;
    private int _nextRequestId;
    private long _lastStartOrDisconnectTicks;
    private long _lastForceRehookTicks;
    private long _connectedAtTicks;
    private volatile byte _activeSlotsBitmask;
    private volatile bool _hasAttemptedInitialStart;
    private volatile bool _isHelperSupportedAndSigned;
    private volatile bool _permanentlyUnsupported;
    private int _consecutiveStartFailures;
    private volatile bool _isActive;
    private volatile bool _shuttingDown;
    private volatile bool _disposed;

    public UIAccessRelayService(
        string instanceScope,
        Action<IntPtr>? preCaptureClipboardExternalWindow = null,
        Action? onActiveStateChanged = null)
    {
        _instanceScope = instanceScope;
        _preCaptureClipboardExternalWindow = preCaptureClipboardExternalWindow;
        _onActiveStateChanged = onActiveStateChanged;
        Current = this;
    }

    public bool IsActive => _isActive && !_shuttingDown && !_disposed;

    public uint HelperProcessId => _helperPid;

    internal byte ActiveSlotsBitmask => IsActive ? _activeSlotsBitmask : (byte)0;

    internal bool IsSlotRegistered(UIAccessHotkeySlot slot) =>
        slot is >= UIAccessHotkeySlot.Main and <= UIAccessHotkeySlot.Clipboard &&
        (ActiveSlotsBitmask & (1 << ((int)slot - 1))) != 0;

    public static bool TryTransferForegroundStatic(IntPtr deskBoxWindowHandle) =>
        Current is { IsActive: true } relay && relay.TryTransferForeground(deskBoxWindowHandle);

    public static bool TryTransferForegroundIfHigherIntegrity(IntPtr deskBoxWindowHandle) =>
        Current is { IsActive: true } relay &&
        Win32Helper.IsForegroundHigherIntegrityThanCurrentProcess() &&
        relay.TryTransferForeground(deskBoxWindowHandle);

    public static bool TryExecutePasteChordStatic(IntPtr targetExternalHwnd) =>
        Current is { IsActive: true } relay && relay.TryExecutePasteChord(targetExternalHwnd);

    public static UIAccessReservedHotkeyMode MapReservedMode(ReservedHotkeyMode mode) =>
        mode switch
        {
            ReservedHotkeyMode.WinSpace => UIAccessReservedHotkeyMode.WinSpace,
            ReservedHotkeyMode.AltSpace => UIAccessReservedHotkeyMode.AltSpace,
            ReservedHotkeyMode.WindowsTap => UIAccessReservedHotkeyMode.WindowsTap,
            ReservedHotkeyMode.DoubleControl => UIAccessReservedHotkeyMode.DoubleCtrl,
            ReservedHotkeyMode.DoubleShift => UIAccessReservedHotkeyMode.DoubleShift,
            ReservedHotkeyMode.DoubleAlt => UIAccessReservedHotkeyMode.DoubleAlt,
            ReservedHotkeyMode.DoubleWindows => UIAccessReservedHotkeyMode.DoubleWin,
            ReservedHotkeyMode.DoubleSpace => UIAccessReservedHotkeyMode.DoubleSpace,
            _ => UIAccessReservedHotkeyMode.None,
        };

    public static uint MapWin32Modifiers(HotkeyModifierKeys modifiers)
    {
        uint flags = 0;
        if (modifiers.HasFlag(HotkeyModifierKeys.Alt))
        {
            flags |= ModAlt;
        }

        if (modifiers.HasFlag(HotkeyModifierKeys.Control))
        {
            flags |= ModControl;
        }

        if (modifiers.HasFlag(HotkeyModifierKeys.Shift))
        {
            flags |= ModShift;
        }

        if (modifiers.HasFlag(HotkeyModifierKeys.Windows))
        {
            flags |= ModWin;
        }

        return flags;
    }

    public Task<bool> TryStartAsync()
    {
        if (_disposed || _shuttingDown)
        {
            return Task.FromResult(false);
        }

        if (_isActive)
        {
            return Task.FromResult(true);
        }

        // A helper that refused with exit 11 (no UIAccess token) cannot come back in this
        // process; only a relaunch of DeskBox re-evaluates the environment.
        if (_permanentlyUnsupported)
        {
            return Task.FromResult(false);
        }

        lock (_stateLock)
        {
            if (_disposed || _shuttingDown)
            {
                return Task.FromResult(false);
            }

            if (_isActive)
            {
                return Task.FromResult(true);
            }

            if (_inFlightStartTask is { IsCompleted: false } existingTask)
            {
                return existingTask;
            }

            _hasAttemptedInitialStart = true;
            Interlocked.Exchange(ref _lastStartOrDisconnectTicks, Environment.TickCount64);

            // Run synchronous WinVerifyTrust checks + ShellExecuteExW(SEE_MASK_NOASYNC)
            // broker launch off the WinUI STA thread so UI frames never stall.
            Task<bool> startedTask = Task.Run(TryStartCoreAsync);
            _inFlightStartTask = startedTask;
            return startedTask;
        }
    }

    private async Task<bool> TryStartCoreAsync()
    {
        try
        {
            if (_disposed || _shuttingDown)
            {
                return false;
            }

            if (_isActive)
            {
                return true;
            }

            if (!UIAccessPlatformInterop.TryValidateLaunchPrerequisites(
                    out _,
                    out string helperExePath,
                    out string prereqReason))
            {
                _isHelperSupportedAndSigned = false;
                _permanentlyUnsupported = true;
                RecordFailure($"prerequisites:{prereqReason}");
                App.LogVerbose($"[UIAccessRelay] Inactive ({prereqReason}); keeping in-process input hooks");
                UiDispatch.RunOrDefer(() => InfoTip.SetElevatedHotkeyNoticeSuppressed(false));
                return false;
            }

            _isHelperSupportedAndSigned = true;

            int sessionId;
            try
            {
                using var currentProc = Process.GetCurrentProcess();
                sessionId = currentProc.SessionId;
            }
            catch
            {
                sessionId = 0;
            }

            string pipeLeafName = $"DeskBox_UIAccess_Ipc_{_instanceScope}_S{sessionId}";
            NamedPipeServerStream? pipe = UIAccessPlatformInterop.TryCreateExclusiveUIAccessPipe(
                pipeLeafName,
                bufferSize: 16 * 1024,
                outboundOnly: false);
            if (pipe is null)
            {
                RecordFailure("pipe-create-failed");
                App.Log($"[UIAccessRelay] Failed to create exclusive pipe '{pipeLeafName}'");
                return false;
            }

            byte[] sessionToken = new byte[SessionTokenBytes];
            RandomNumberGenerator.Fill(sessionToken);
            using var startupCts = new CancellationTokenSource(HandshakeTimeoutMs);

            IntPtr helperHandle = IntPtr.Zero;
            try
            {
                Task acceptTask = pipe.WaitForConnectionAsync(startupCts.Token);
                (bool launched, uint childPid, IntPtr hProcess, int launchErr, int helperExitCode) =
                    await UIAccessPlatformInterop.TryLaunchUIAccessHelperAsync(
                    helperExePath,
                    pipeLeafName,
                    sessionToken,
                    _instanceScope,
                    sessionId,
                    startupCts.Token).ConfigureAwait(false);
                helperHandle = hProcess;
                if (!launched || childPid == 0)
                {
                    // A direct-launch helper that quit before reading the token is classified
                    // by how it exited; anything else is a plain launch refusal.
                    if (helperExitCode != 0)
                    {
                        ApplyEarlyHelperExit(helperExitCode);
                    }
                    else
                    {
                        RecordFailure($"launch-declined:error={launchErr}");
                    }

                    App.Log($"[UIAccessRelay] Helper launch declined (error={launchErr}); keeping in-process input hooks");
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    CloseProcessHandle(ref helperHandle);
                    return false;
                }

                // A helper that refuses (trust check, no UIAccess token) exits within
                // milliseconds, long before the handshake budget runs out. Resolve on that
                // exit instead of waiting the budget out: this start is awaited on the
                // sequential startup chain, so every saved second here is startup time.
                int? earlyExitCode = await WaitForHelperExitOrConnectionAsync(
                    helperHandle,
                    acceptTask,
                    startupCts.Token).ConfigureAwait(false);
                if (earlyExitCode is { } exitedWith)
                {
                    await AbandonPendingAcceptAsync(acceptTask, startupCts, pipe).ConfigureAwait(false);
                    CloseProcessHandle(ref helperHandle);
                    ApplyEarlyHelperExit(exitedWith);
                    return false;
                }

                await acceptTask.ConfigureAwait(false);

                if (!Win32Helper.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientPid) ||
                    clientPid != childPid)
                {
                    RecordFailure("handshake:client-pid-mismatch");
                    App.Log($"[UIAccessRelay] Pipe client PID mismatch (connected={clientPid}, expected={childPid}); aborting");
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    CloseProcessHandle(ref helperHandle);
                    return false;
                }

                (byte helloKind, byte[] helloPayload) =
                    await ReadRawFrameAsync(pipe, startupCts.Token).ConfigureAwait(false);
                if (helloKind != MsgHandshakeHello ||
                    helloPayload.Length != 37 ||
                    !CryptographicOperations.FixedTimeEquals(helloPayload.AsSpan(0, SessionTokenBytes), sessionToken) ||
                    helloPayload[36] != 1)
                {
                    await WriteRawFrameAsync(pipe, MsgHandshakeAck, new byte[] { 0 }, startupCts.Token).ConfigureAwait(false);
                    RecordFailure("handshake:token-or-uiaccess-verification-failed");
                    App.Log("[UIAccessRelay] Handshake token or TokenUIAccess verification failed; falling back");
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    CloseProcessHandle(ref helperHandle);
                    return false;
                }

                await WriteRawFrameAsync(pipe, MsgHandshakeAck, new byte[] { 1 }, startupCts.Token).ConfigureAwait(false);

                var sessionCts = new CancellationTokenSource();
                bool disposedDuringStart = false;
                long connectedNow = Environment.TickCount64;
                lock (_stateLock)
                {
                    if (_disposed || _shuttingDown)
                    {
                        disposedDuringStart = true;
                    }
                    else
                    {
                        _pipe = pipe;
                        _sessionCts = sessionCts;
                        _helperPid = childPid;
                        _helperProcessHandle = helperHandle;
                        helperHandle = IntPtr.Zero;
                        _activeSlotsBitmask = 0;
                        Array.Clear(_lastSlotWin32Errors);
                        Interlocked.Exchange(ref _connectedAtTicks, connectedNow);
                        Interlocked.Exchange(ref _lastStartOrDisconnectTicks, connectedNow);
                        _isActive = true;
                        _readerTask = Task.Run(() => ReadLoopAsync(pipe, sessionCts.Token));
                    }
                }

                if (disposedDuringStart)
                {
                    sessionCts.Dispose();
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    CloseProcessHandle(ref helperHandle);
                    return false;
                }

                App.Log($"[UIAccessRelay] Connected and authenticated (helperPid={childPid})");
                _noResponseBreaker.Reset();
                Interlocked.Exchange(ref _consecutiveStartFailures, 0);
                RecordFailure(null);
                UiDispatch.RunOrDefer(() =>
                {
                    InfoTip.SetElevatedHotkeyNoticeSuppressed(true);
                    _onActiveStateChanged?.Invoke();
                });
                return true;
            }
            catch (Exception ex)
            {
                RecordFailure($"handshake:{ex.GetType().Name}");
                App.Log($"[UIAccessRelay] Startup handshake did not complete ({ex.GetType().Name}: {ex.Message}); keeping in-process input hooks");
                try
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                CloseProcessHandle(ref helperHandle);
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sessionToken);
            }
        }
        finally
        {
            if (!_isActive)
            {
                Interlocked.Exchange(ref _lastStartOrDisconnectTicks, Environment.TickCount64);
                Interlocked.Increment(ref _consecutiveStartFailures);
            }

            lock (_stateLock)
            {
                _inFlightStartTask = null;
            }
        }
    }

    /// <summary>
    /// Cooldown before the next recovery restart after <paramref name="consecutiveFailures"/>
    /// failed starts in a row: 15 s, doubling per failure, capped at
    /// <see cref="RecoveryRestartMaxCooldownMs"/>. A connected session returns it to the first
    /// step, so the first retry after any loss is never delayed by earlier history.
    /// </summary>
    internal static long RecoveryRestartCooldownForFailures(int consecutiveFailures)
    {
        if (consecutiveFailures <= 1)
        {
            return RecoveryRestartCooldownMs;
        }

        int step = Math.Min(consecutiveFailures - 1, 16);
        return Math.Min(RecoveryRestartCooldownMs << step, RecoveryRestartMaxCooldownMs);
    }

    internal static bool ShouldAllowRecoveryRestart(
        bool disposedOrShuttingDown,
        bool isActive,
        bool hasAttemptedInitialStart,
        bool isHelperSupportedAndSigned,
        long nowTicks,
        long lastAttemptOrDisconnectTicks,
        long cooldownMs = RecoveryRestartCooldownMs)
    {
        if (disposedOrShuttingDown ||
            isActive ||
            !hasAttemptedInitialStart ||
            !isHelperSupportedAndSigned)
        {
            return false;
        }

        if (lastAttemptOrDisconnectTicks <= 0)
        {
            return true;
        }

        return nowTicks - lastAttemptOrDisconnectTicks >= cooldownMs;
    }

    /// <summary>
    /// Polls the helper's exit code while the pipe connection is still pending. Returns the
    /// exit code when the process ended first, or null when the connection won, the budget
    /// ran out, or the process is still running. Uses <c>GetExitCodeProcess</c> rather than
    /// a wait so it works on any handle that can be queried, including the one
    /// ShellExecuteExW hands back.
    /// </summary>
    private static async Task<int?> WaitForHelperExitOrConnectionAsync(
        IntPtr helperHandle,
        Task acceptTask,
        CancellationToken startupToken)
    {
        while (!acceptTask.IsCompleted)
        {
            if (DragDropPermissionNativeMethods.GetExitCodeProcess(helperHandle, out uint exitCode) &&
                exitCode != StillActive)
            {
                return unchecked((int)exitCode);
            }

            if (startupToken.IsCancellationRequested)
            {
                break;
            }

            await Task.WhenAny(acceptTask, Task.Delay(HelperExitPollIntervalMs, startupToken)).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task AbandonPendingAcceptAsync(
        Task acceptTask,
        CancellationTokenSource startupCts,
        NamedPipeServerStream pipe)
    {
        try
        {
            startupCts.Cancel();
            await acceptTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
        }

        await pipe.DisposeAsync().ConfigureAwait(false);
    }

    internal static UIAccessHelperExitKind ClassifyHelperExit(int exitCode) =>
        exitCode == HelperExitNoUiAccessToken
            ? UIAccessHelperExitKind.PermanentlyUnsupported
            : UIAccessHelperExitKind.Retryable;

    private void ApplyEarlyHelperExit(int exitCode)
    {
        RecordFailure($"helper-exit:{exitCode}");
        if (ClassifyHelperExit(exitCode) == UIAccessHelperExitKind.PermanentlyUnsupported)
        {
            // "Permanent" lasts for this process only: _permanentlyUnsupported gates both the
            // recovery restarts and TryStartAsync, and a relaunch of DeskBox re-evaluates the
            // environment.
            _permanentlyUnsupported = true;
            App.Log($"[UIAccessRelay] Inactive (helper exit={exitCode}: no UIAccess token); keeping in-process input hooks");
            return;
        }

        App.Log($"[UIAccessRelay] Helper exited before the handshake (exit={exitCode}); keeping in-process input hooks");
    }

    public bool TryForceRehook()
    {
        if (!IsActive)
        {
            return false;
        }

        Interlocked.Exchange(ref _lastForceRehookTicks, Environment.TickCount64);
        uint requestId = NextRequestId();
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, requestId);

        return TrySendRequestSync(
                   UIAccessCommandKind.ForceRehook,
                   requestId,
                   payload,
                   SyncCommandTimeoutMs,
                   out byte replyKind,
                   out byte[]? replyPayload) &&
               replyKind == MsgBoolAck &&
               replyPayload is { Length: 9 } &&
               replyPayload[4] == 1;
    }

    public void OnLifecycleRecoveryRequested()
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (IsActive)
        {
            long connectedAt = Interlocked.Read(ref _connectedAtTicks);
            if (connectedAt != 0 && now - connectedAt < ForceRehookCoalesceMs)
            {
                return;
            }

            long lastRehook = Interlocked.Read(ref _lastForceRehookTicks);
            if (lastRehook != 0 && now - lastRehook < ForceRehookCoalesceMs)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastForceRehookTicks, now, lastRehook) != lastRehook)
            {
                return;
            }

            _ = Task.Run(() =>
            {
                if (!TryForceRehook())
                {
                    App.LogVerbose("[UIAccessRelay] Lifecycle force-rehook did not complete");
                }
            });
            return;
        }

        lock (_stateLock)
        {
            if (_inFlightStartTask is { IsCompleted: false })
            {
                return;
            }
        }

        long lastAttempt = Interlocked.Read(ref _lastStartOrDisconnectTicks);
        if (!ShouldAllowRecoveryRestart(
                disposedOrShuttingDown: _disposed || _shuttingDown,
                isActive: _isActive,
                hasAttemptedInitialStart: _hasAttemptedInitialStart,
                isHelperSupportedAndSigned: _isHelperSupportedAndSigned && !_permanentlyUnsupported,
                nowTicks: now,
                lastAttemptOrDisconnectTicks: lastAttempt,
                cooldownMs: RecoveryRestartCooldownForFailures(_consecutiveStartFailures)))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastStartOrDisconnectTicks, now, lastAttempt) != lastAttempt)
        {
            return;
        }

        App.Log("[UIAccessRelay] Retrying helper launch on lifecycle recovery after cooldown");
        _ = TryStartAsync();
    }

    public bool TryRegisterChord(
        UIAccessHotkeySlot slot,
        GlobalHotkeyGesture gesture,
        Action<bool> onFired,
        out int win32Error)
    {
        win32Error = 1400;
        if (!IsActive)
        {
            return false;
        }

        int idx = (int)slot - 1;
        var desired = new SlotRegistrationSpec
        {
            Enabled = true,
            Suspended = false,
            IsReserved = false,
            ReservedMode = UIAccessReservedHotkeyMode.None,
            Modifiers = MapWin32Modifiers(gesture.Modifiers),
            VirtualKey = (uint)gesture.VirtualKey,
        };

        lock (_stateLock)
        {
            _slotHandlers[idx] = onFired;
            _slots[idx] = desired;
        }

        if (TrySendSyncHotkeys(out bool slotRegistered, slot, out win32Error) && slotRegistered)
        {
            return true;
        }

        lock (_stateLock)
        {
            _slots[idx] = default;
            _slotHandlers[idx] = null;
        }

        if (IsActive && IsSlotRegistered(slot))
        {
            _ = TrySendSyncHotkeys(out _, slot, out _);
        }

        return false;
    }

    public bool TryRegisterReserved(
        UIAccessHotkeySlot slot,
        ReservedHotkeyMode mode,
        Action<bool> onFired,
        out int win32Error)
    {
        win32Error = 1400;
        if (!IsActive)
        {
            return false;
        }

        UIAccessReservedHotkeyMode wireMode = MapReservedMode(mode);
        if (wireMode == UIAccessReservedHotkeyMode.None)
        {
            return false;
        }

        int idx = (int)slot - 1;
        var desired = new SlotRegistrationSpec
        {
            Enabled = true,
            Suspended = false,
            IsReserved = true,
            ReservedMode = wireMode,
            Modifiers = 0,
            VirtualKey = 0,
        };

        lock (_stateLock)
        {
            _slotHandlers[idx] = onFired;
            _slots[idx] = desired;
        }

        if (TrySendSyncHotkeys(out bool slotRegistered, slot, out win32Error) && slotRegistered)
        {
            return true;
        }

        lock (_stateLock)
        {
            _slots[idx] = default;
            _slotHandlers[idx] = null;
        }

        if (IsActive && IsSlotRegistered(slot))
        {
            _ = TrySendSyncHotkeys(out _, slot, out _);
        }

        return false;
    }

    public void UnregisterSlot(UIAccessHotkeySlot slot)
    {
        int idx = (int)slot - 1;
        if ((uint)idx >= 3u)
        {
            return;
        }

        bool shouldSync;
        lock (_stateLock)
        {
            shouldSync = _slots[idx].Enabled && _isActive && !_shuttingDown && !_disposed;
            _slots[idx] = default;
            _slotHandlers[idx] = null;
        }

        if (!shouldSync || _shuttingDown || _disposed || !IsActive)
        {
            return;
        }

        _ = TrySendSyncHotkeys(out _, slot, out _);
    }

    public bool TrySetDesktopDoubleClickEnabled(
        bool enabled,
        Action<int, int, uint, uint>? onMouseDown,
        out int win32Error)
    {
        win32Error = 1400;
        if (!enabled && (_disposed || _shuttingDown || !IsActive))
        {
            lock (_stateLock)
            {
                _mouseDownHandler = null;
            }

            win32Error = 0;
            return true;
        }

        if (!IsActive)
        {
            return false;
        }

        lock (_stateLock)
        {
            _mouseDownHandler = enabled ? onMouseDown : null;
        }

        uint requestId = NextRequestId();
        byte[] payload = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), requestId);
        payload[4] = enabled ? (byte)1 : (byte)0;

        if (!TrySendRequestSync(
                UIAccessCommandKind.SetDesktopDoubleClickEnabled,
                requestId,
                payload,
                SyncCommandTimeoutMs,
                out byte replyKind,
                out byte[]? replyPayload) ||
            replyKind != MsgSetDesktopDoubleClickAck ||
            replyPayload is not { Length: 9 })
        {
            if (enabled)
            {
                lock (_stateLock)
                {
                    _mouseDownHandler = null;
                }
            }

            return false;
        }

        bool active = replyPayload[4] == 1;
        win32Error = (int)BinaryPrimitives.ReadUInt32LittleEndian(replyPayload.AsSpan(5, 4));
        if (enabled && !active)
        {
            lock (_stateLock)
            {
                _mouseDownHandler = null;
            }

            return false;
        }

        return !enabled || active;
    }

    public bool TryTransferForeground(IntPtr deskBoxWindowHandle)
    {
        if (!IsActive || deskBoxWindowHandle == IntPtr.Zero)
        {
            return false;
        }

        uint requestId = NextRequestId();
        byte[] payload = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), requestId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), deskBoxWindowHandle.ToInt64());

        return TrySendRequestSync(
                   UIAccessCommandKind.TransferForeground,
                   requestId,
                   payload,
                   ForegroundCommandTimeoutMs,
                   out byte replyKind,
                   out byte[]? replyPayload) &&
               replyKind == MsgBoolAck &&
               replyPayload is { Length: 9 } &&
               replyPayload[4] == 1;
    }

    public bool TryExecutePasteChord(IntPtr targetExternalHwnd)
    {
        if (!IsActive || targetExternalHwnd == IntPtr.Zero)
        {
            return false;
        }

        uint requestId = NextRequestId();
        byte[] payload = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), requestId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), targetExternalHwnd.ToInt64());

        return TrySendRequestSync(
                   UIAccessCommandKind.ExecutePasteChord,
                   requestId,
                   payload,
                   PasteChordTimeoutMs,
                   out byte replyKind,
                   out byte[]? replyPayload) &&
               replyKind == MsgBoolAck &&
               replyPayload is { Length: 9 } &&
               replyPayload[4] == 1;
    }

    private bool TrySendSyncHotkeys(
        out bool targetSlotRegistered,
        UIAccessHotkeySlot targetSlot,
        out int targetSlotWin32Error)
    {
        targetSlotRegistered = false;
        targetSlotWin32Error = 1400;

        uint requestId = NextRequestId();
        byte[] payload = new byte[6 + 3 * 12];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), requestId);

        lock (_stateLock)
        {
            bool anySuspended = _slots[0].Suspended || _slots[1].Suspended || _slots[2].Suspended;
            payload[4] = anySuspended ? (byte)1 : (byte)0;
            payload[5] = 3;
            for (int i = 0; i < 3; i++)
            {
                int offset = 6 + i * 12;
                ref readonly SlotRegistrationSpec spec = ref _slots[i];
                payload[offset] = (byte)(i + 1);
                payload[offset + 1] = spec.Enabled && !spec.Suspended ? (byte)1 : (byte)0;
                payload[offset + 2] = spec.IsReserved ? (byte)1 : (byte)0;
                payload[offset + 3] = (byte)spec.ReservedMode;
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + 4, 4), spec.Modifiers);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset + 8, 4), spec.VirtualKey);
            }
        }

        if (!TrySendRequestSync(
                UIAccessCommandKind.SyncHotkeys,
                requestId,
                payload,
                SyncCommandTimeoutMs,
                out byte replyKind,
                out byte[]? replyPayload) ||
            replyKind != MsgSyncHotkeysAck ||
            replyPayload is null ||
            !TryParseSyncHotkeysAck(
                replyPayload,
                targetSlot,
                out byte activeMask,
                out targetSlotRegistered,
                out targetSlotWin32Error,
                _lastSlotWin32Errors,
                _stateLock))
        {
            return false;
        }

        _activeSlotsBitmask = activeMask;
        return true;
    }

    internal static bool TryParseSyncHotkeysAck(
        ReadOnlySpan<byte> replyPayload,
        UIAccessHotkeySlot targetSlot,
        out byte activeSlotsBitmask,
        out bool targetSlotRegistered,
        out int targetSlotWin32Error,
        int[]? perSlotErrors = null,
        object? errorsLock = null)
    {
        activeSlotsBitmask = 0;
        targetSlotRegistered = false;
        targetSlotWin32Error = 1400;

        if (replyPayload.Length < 5)
        {
            return false;
        }

        int count = replyPayload[4];
        if (replyPayload.Length != 5 + count * 6)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            int offset = 5 + i * 6;
            byte slotId = replyPayload[offset];
            bool registered = replyPayload[offset + 1] == 1;
            int err = (int)BinaryPrimitives.ReadUInt32LittleEndian(replyPayload.Slice(offset + 2, 4));

            if (slotId is >= 1 and <= 3)
            {
                int slotIdx = slotId - 1;
                if (registered)
                {
                    activeSlotsBitmask |= (byte)(1 << slotIdx);
                }

                if (perSlotErrors is not null && slotIdx < perSlotErrors.Length)
                {
                    if (errorsLock is not null)
                    {
                        lock (errorsLock)
                        {
                            perSlotErrors[slotIdx] = err;
                        }
                    }
                    else
                    {
                        perSlotErrors[slotIdx] = err;
                    }
                }
            }

            if (slotId == (byte)targetSlot)
            {
                targetSlotRegistered = registered;
                targetSlotWin32Error = err;
            }
        }

        return true;
    }

    private bool TrySendRequestSync(
        UIAccessCommandKind commandKind,
        uint requestId,
        byte[] payload,
        int timeoutMs,
        out byte replyKind,
        out byte[]? replyPayload)
    {
        replyKind = 0;
        replyPayload = null;

        NamedPipeServerStream? pipe;
        CancellationToken sessionToken;
        bool failFastEligible = IsFailFastEligible(commandKind);
        if (failFastEligible && _noResponseBreaker.IsOpen(Environment.TickCount64))
        {
            App.LogVerbose($"[UIAccessRelay] No-response circuit open; {commandKind} falls back without the helper");
            return false;
        }

        lock (_stateLock)
        {
            if (!_isActive || _shuttingDown || _disposed || _pipe is null || _sessionCts is null)
            {
                return false;
            }

            pipe = _pipe;
            sessionToken = _sessionCts.Token;
        }

        var tcs = new TaskCompletionSource<(byte Kind, byte[] Payload)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = tcs;

        Task<(byte Kind, byte[] Payload)>? responseTask = null;
        try
        {
            responseTask = SendAndWaitAsync(
                pipe,
                (byte)commandKind,
                payload,
                tcs.Task,
                timeoutMs,
                sessionToken);
            if (!responseTask.Wait(timeoutMs + 100))
            {
                CountHelperTimeout(failFastEligible);
                return false;
            }

            (replyKind, replyPayload) = responseTask.GetAwaiter().GetResult();
            // Any reply is proof of life, including a recovery probe's.
            _noResponseBreaker.Reset();
            return true;
        }
        catch (Exception ex) when (
            responseTask is { IsCanceled: true } &&
            !sessionToken.IsCancellationRequested &&
            ex is AggregateException or OperationCanceledException)
        {
            // The normal timeout lands here, not in the branch above: SendAndWaitAsync cancels
            // its task when the budget runs out and Wait() reports a cancelled task by
            // throwing, so the count has to live in this handler too.
            CountHelperTimeout(failFastEligible);
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }

        void CountHelperTimeout(bool eligible)
        {
            if (eligible &&
                _noResponseBreaker.RecordTimeout(Environment.TickCount64))
            {
                App.Log(
                    $"[UIAccessRelay] Helper stopped answering " +
                    $"({UIAccessNoResponseCircuitBreaker.TripThreshold} timeouts in {UIAccessNoResponseCircuitBreaker.WindowMs} ms); " +
                    $"user commands fall back locally for {UIAccessNoResponseCircuitBreaker.OpenMs} ms");
            }
        }
    }

    /// <summary>
    /// Only the commands a user action waits on behind a synchronous call are circuit
    /// protected. ForceRehook is the recovery probe that must keep reaching a hung helper,
    /// and SyncHotkeys is a registration round-trip whose failure would push the slot back
    /// to local hooks; short-circuiting either would turn a slow spell into a lost relay.
    /// </summary>
    internal static bool IsFailFastEligible(UIAccessCommandKind commandKind) =>
        commandKind is UIAccessCommandKind.SetDesktopDoubleClickEnabled
            or UIAccessCommandKind.TransferForeground
            or UIAccessCommandKind.ExecutePasteChord;

    private async Task<(byte Kind, byte[] Payload)> SendAndWaitAsync(
        NamedPipeServerStream pipe,
        byte kind,
        byte[] payload,
        Task<(byte Kind, byte[] Payload)> replyTask,
        int timeoutMs,
        CancellationToken sessionToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        timeoutCts.CancelAfter(timeoutMs);

        await _writeGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        try
        {
            await WriteRawFrameAsync(pipe, kind, payload, timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        return await replyTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                (byte kind, byte[] payload) = await ReadRawFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
                switch (kind)
                {
                    case MsgSyncHotkeysAck:
                    case MsgSetDesktopDoubleClickAck:
                    case MsgBoolAck:
                        if (payload.Length >= 4)
                        {
                            uint reqId = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
                            if (_pendingRequests.TryRemove(reqId, out var waiter))
                            {
                                waiter.TrySetResult((kind, payload));
                            }
                        }
                        break;

                    case EvtHotkeyFired:
                        if (payload.Length == 18)
                        {
                            byte slot = payload[0];
                            bool isReserved = payload[1] == 1;
                            IntPtr externalFg = (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(2, 8));
                            DispatchHotkeyFired(slot, isReserved, externalFg);
                        }
                        break;

                    case EvtDesktopMouseDown:
                        if (payload.Length == 16)
                        {
                            int x = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
                            int y = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
                            uint time = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8, 4));
                            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12, 4));
                            Action<int, int, uint, uint>? mouseHandler;
                            lock (_stateLock)
                            {
                                mouseHandler = _mouseDownHandler;
                            }
                            mouseHandler?.Invoke(x, y, time, flags);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                RecordFailure($"disconnected:{ex.GetType().Name}");
                App.Log($"[UIAccessRelay] Pipe disconnected ({ex.GetType().Name}: {ex.Message}); reverting to in-process input hooks");
            }
        }
        finally
        {
            HandleDisconnected(pipe);
        }
    }

    private void DispatchHotkeyFired(byte slot, bool isReserved, IntPtr externalForegroundHwnd)
    {
        if (slot is < 1 or > 3)
        {
            return;
        }

        if (slot == (byte)UIAccessHotkeySlot.Clipboard && externalForegroundHwnd != IntPtr.Zero)
        {
            try
            {
                _preCaptureClipboardExternalWindow?.Invoke(externalForegroundHwnd);
            }
            catch
            {
            }
        }

        Action<bool>? handler;
        lock (_stateLock)
        {
            handler = _slotHandlers[slot - 1];
        }

        try
        {
            handler?.Invoke(isReserved);
        }
        catch (Exception ex)
        {
            App.Log($"[UIAccessRelay] Slot {slot} callback threw: {ex.Message}");
        }
    }

    private void HandleDisconnected(NamedPipeServerStream disconnectedPipe)
    {
        bool wasActive = false;
        lock (_stateLock)
        {
            if (ReferenceEquals(_pipe, disconnectedPipe))
            {
                wasActive = _isActive;
                _isActive = false;
                _activeSlotsBitmask = 0;
                _pipe = null;
                _helperPid = 0;
                CloseProcessHandle(ref _helperProcessHandle);
                Interlocked.Exchange(ref _lastStartOrDisconnectTicks, Environment.TickCount64);
                // A dead session says nothing about the next one: the reconnect starts clean.
                _noResponseBreaker.Reset();
            }
        }

        foreach (var pair in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }

        if (wasActive && !_disposed)
        {
            UiDispatch.RunOrDefer(() =>
            {
                InfoTip.SetElevatedHotkeyNoticeSuppressed(false);
                _onActiveStateChanged?.Invoke();
            });
        }
    }

    internal static async Task WriteRawFrameAsync(
        Stream stream,
        byte kind,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFramePayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        byte[] frame = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), ProtocolMagic);
        frame[4] = ProtocolVersion;
        frame[5] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)payload.Length);
        payload.Span.CopyTo(frame.AsSpan(HeaderSize));

        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<(byte Kind, byte[] Payload)> ReadRawFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != ProtocolMagic || header[4] != ProtocolVersion)
        {
            throw new InvalidDataException("Invalid UIAccess relay protocol header.");
        }

        byte kind = header[5];
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
        if (length > MaxFramePayloadBytes)
        {
            throw new InvalidDataException("Oversized UIAccess relay payload.");
        }

        byte[] payload = length == 0 ? [] : new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        return (kind, payload);
    }

    private uint NextRequestId() => unchecked((uint)Interlocked.Increment(ref _nextRequestId));

    private static void CloseProcessHandle(ref IntPtr handle)
    {
        IntPtr raw = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (raw != IntPtr.Zero)
        {
            _ = UIAccessPlatformInterop.CloseHandle(raw);
        }
    }

    public void Dispose()
    {
        NamedPipeServerStream? pipe;
        CancellationTokenSource? cts;
        IntPtr helperHandle;
        uint helperPid;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _shuttingDown = true;
            _disposed = true;
            _isActive = false;
            _activeSlotsBitmask = 0;
            pipe = _pipe;
            _pipe = null;
            cts = _sessionCts;
            _sessionCts = null;
            helperHandle = _helperProcessHandle;
            _helperProcessHandle = IntPtr.Zero;
            helperPid = _helperPid;
            _helperPid = 0;
            _mouseDownHandler = null;
            Array.Clear(_slots);
            Array.Clear(_slotHandlers);
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }
        }

        if (pipe is { IsConnected: true })
        {
            bool gateAcquired = false;
            try
            {
                gateAcquired = _writeGate.Wait(50);
                if (gateAcquired)
                {
                    uint reqId = NextRequestId();
                    byte[] shutdownPayload = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(shutdownPayload, reqId);
                    using var shutdownCts = new CancellationTokenSource(100);
                    WriteRawFrameAsync(pipe, (byte)UIAccessCommandKind.Shutdown, shutdownPayload, shutdownCts.Token)
                        .GetAwaiter()
                        .GetResult();
                }
            }
            catch
            {
            }
            finally
            {
                if (gateAcquired)
                {
                    try
                    {
                        _writeGate.Release();
                    }
                    catch
                    {
                    }
                }
            }
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
        }

        foreach (var pair in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(pair.Key, out var pending))
            {
                pending.TrySetCanceled();
            }
        }

        try
        {
            pipe?.Dispose();
        }
        catch
        {
        }

        cts?.Dispose();
        if (helperHandle != IntPtr.Zero)
        {
            const uint WaitObject0 = 0x0000_0000;
            if (UIAccessPlatformInterop.WaitForSingleObject(helperHandle, 150) != WaitObject0)
            {
                UIAccessPlatformInterop.TryTerminateHelperProcess(helperHandle, helperPid);
            }

            _ = UIAccessPlatformInterop.CloseHandle(helperHandle);
        }
    }
}

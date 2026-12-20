// Copyright (c) DeskBox. All rights reserved.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public class UIAccessRelaySecurityTests
{
    [Fact]
    public void VerifyOfficialAuthenticodeSignature_DelegatesToTrustVerifierAndRejectsMissingOrNonDeskBoxFiles()
    {
        UIAccessAuthenticodeStatus missing = UIAccessPlatformInterop.VerifyOfficialAuthenticodeSignature(
            Path.Combine(Path.GetTempPath(), $"deskbox-missing-{Guid.NewGuid():N}.exe"));
        Assert.False(missing.IsTrustedOfficialBinary);
        Assert.Equal("file-not-found", missing.Reason);

        string tempUnsigned = Path.Combine(Path.GetTempPath(), $"deskbox-unsigned-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(tempUnsigned, [0x4D, 0x5A, 0x90, 0x00]);
        try
        {
            UIAccessAuthenticodeStatus unsignedStatus =
                UIAccessPlatformInterop.VerifyOfficialAuthenticodeSignature(tempUnsigned);
            Assert.False(unsignedStatus.IsTrustedOfficialBinary);
        }
        finally
        {
            File.Delete(tempUnsigned);
        }

        string explorerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");
        if (File.Exists(explorerPath))
        {
            UIAccessAuthenticodeStatus systemBinaryStatus =
                UIAccessPlatformInterop.VerifyOfficialAuthenticodeSignature(explorerPath);
            Assert.False(systemBinaryStatus.IsTrustedOfficialBinary);
        }
    }

    [Fact]
    public void CommandVocabulary_RemainsBoundedAndIncludesForceRehook()
    {
        UIAccessCommandKind[] kinds = Enum.GetValues<UIAccessCommandKind>();
        Assert.Equal(
            [
                UIAccessCommandKind.SyncHotkeys,
                UIAccessCommandKind.SetDesktopDoubleClickEnabled,
                UIAccessCommandKind.TransferForeground,
                UIAccessCommandKind.ExecutePasteChord,
                UIAccessCommandKind.Shutdown,
                UIAccessCommandKind.ForceRehook,
            ],
            kinds);
        Assert.Equal((byte)0x06, (byte)UIAccessCommandKind.ForceRehook);
    }

    [Fact]
    public void TryParseSyncHotkeysAck_TracksActiveBitmaskAndPerSlotErrorsAcrossAllThreeSlots()
    {
        byte[] payload = new byte[5 + 3 * 6];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), 42u);
        payload[4] = 3;

        // Slot 1: registered
        payload[5] = 1;
        payload[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(7, 4), 0u);

        // Slot 2: conflict error 1409
        payload[11] = 2;
        payload[12] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(13, 4), 1409u);

        // Slot 3: registered
        payload[17] = 3;
        payload[18] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(19, 4), 0u);

        int[] slotErrors = new int[3];
        bool ok = UIAccessRelayService.TryParseSyncHotkeysAck(
            payload,
            UIAccessHotkeySlot.Search,
            out byte activeBitmask,
            out bool searchRegistered,
            out int searchError,
            slotErrors);

        Assert.True(ok);
        Assert.Equal(0b101, activeBitmask);
        Assert.False(searchRegistered);
        Assert.Equal(1409, searchError);
        Assert.Equal([0, 1409, 0], slotErrors);
    }

    [Fact]
    public void ShouldAllowRecoveryRestart_EnforcesSupportAndFifteenSecondCooldown()
    {
        Assert.True(UIAccessRelayService.RecoveryRestartCooldownMs >= 15_000);

        // Disallowed before initial startup attempt or when helper is unsupported/unsigned.
        Assert.False(UIAccessRelayService.ShouldAllowRecoveryRestart(
            disposedOrShuttingDown: false,
            isActive: false,
            hasAttemptedInitialStart: false,
            isHelperSupportedAndSigned: true,
            nowTicks: 50_000,
            lastAttemptOrDisconnectTicks: 10_000));

        Assert.False(UIAccessRelayService.ShouldAllowRecoveryRestart(
            disposedOrShuttingDown: false,
            isActive: false,
            hasAttemptedInitialStart: true,
            isHelperSupportedAndSigned: false,
            nowTicks: 50_000,
            lastAttemptOrDisconnectTicks: 10_000));

        // Disallowed while within 15s cooldown window.
        Assert.False(UIAccessRelayService.ShouldAllowRecoveryRestart(
            disposedOrShuttingDown: false,
            isActive: false,
            hasAttemptedInitialStart: true,
            isHelperSupportedAndSigned: true,
            nowTicks: 24_999,
            lastAttemptOrDisconnectTicks: 10_000));

        // Allowed once >= 15s cooldown has elapsed on a supported/signed installation.
        Assert.True(UIAccessRelayService.ShouldAllowRecoveryRestart(
            disposedOrShuttingDown: false,
            isActive: false,
            hasAttemptedInitialStart: true,
            isHelperSupportedAndSigned: true,
            nowTicks: 25_000,
            lastAttemptOrDisconnectTicks: 10_000));
    }

    [Fact]
    public async Task DisposedRelay_FastReturnsOnUnregisterAndDoubleClickDisableWithoutBlocking()
    {
        var relay = new UIAccessRelayService($"test_{Guid.NewGuid():N}");
        relay.Dispose();

        relay.UnregisterSlot(UIAccessHotkeySlot.Main);
        relay.UnregisterSlot(UIAccessHotkeySlot.Search);
        relay.UnregisterSlot(UIAccessHotkeySlot.Clipboard);

        bool disabledOk = relay.TrySetDesktopDoubleClickEnabled(false, null, out int err);
        Assert.True(disabledOk);
        Assert.Equal(0, err);
        Assert.False(await relay.TryStartAsync());
    }

    [Fact]
    public void RelayedHotkeyDispatch_MarshalsToUiQueueBeforeEvaluatingDoubleTapChordGate()
    {
        var uiQueue = new ConcurrentQueue<Action>();
        var gate = new DoubleTapChordGate();
        var activation = GlobalHotkeyActivation.FromDoubleTapChord(
            new GlobalHotkeyGesture(HotkeyModifierKeys.Control | HotkeyModifierKeys.Alt, 0x44));

        int gateEvaluations = 0;
        int triggeredCount = 0;
        int observedGateThreadId = -1;

        var pipeThread = new Thread(() =>
        {
            for (int tap = 0; tap < 2; tap++)
            {
                long capturedTick = 10_000 + tap * 120;
                bool queued = GlobalHotkeyService.DispatchRelayedHotkeyThroughQueue(
                    uiQueue.EnqueueAndReturnTrue,
                    () =>
                    {
                        observedGateThreadId = Environment.CurrentManagedThreadId;
                        Interlocked.Increment(ref gateEvaluations);
                        if (GlobalHotkeyService.ShouldPassDoubleTapChordGate(activation, gate, capturedTick))
                        {
                            Interlocked.Increment(ref triggeredCount);
                        }
                    });
                Assert.True(queued);
            }
        });
        pipeThread.Start();
        pipeThread.Join();

        // Before draining the UI dispatcher queue, DoubleTapChordGate was never touched on the pipe thread.
        Assert.Equal(0, gateEvaluations);
        Assert.Equal(0, triggeredCount);

        int drainThreadId = Environment.CurrentManagedThreadId;
        Assert.NotEqual(pipeThread.ManagedThreadId, drainThreadId);
        while (uiQueue.TryDequeue(out Action? workItem))
        {
            workItem();
        }

        Assert.Equal(drainThreadId, observedGateThreadId);
        Assert.Equal(2, gateEvaluations);
        Assert.Equal(1, triggeredCount);
    }

    [Fact]
    public void ClassifyHelperExit_TreatsOnlyNoUiAccessTokenAsPermanent_AndMatchesHelperConstant()
    {
        Assert.Equal(
            UIAccessHelperExitKind.PermanentlyUnsupported,
            UIAccessRelayService.ClassifyHelperExit(UIAccessRelayService.HelperExitNoUiAccessToken));
        Assert.Equal(UIAccessHelperExitKind.PermanentlyUnsupported, UIAccessRelayService.ClassifyHelperExit(11));

        // Trust refusal, handshake failure, crash codes and "unknown" all stay retryable.
        foreach (int exitCode in new[] { 0, 1, 2, 10, 12, unchecked((int)0xC000_0005), -1 })
        {
            Assert.Equal(UIAccessHelperExitKind.Retryable, UIAccessRelayService.ClassifyHelperExit(exitCode));
        }

        // The number is a cross-process contract with the helper's source.
        string helperSource = File.ReadAllText(TestPaths.FromRepository("native/deskbox-uiaccess/src/main.rs"));
        Assert.Matches(@"const EXIT_NO_UIACCESS_TOKEN:\s*i32\s*=\s*11\s*;", helperSource);
    }

    [Fact]
    public void FailFastEligibility_CoversUserCommandsOnly_RecoveryProbesStayExempt()
    {
        Assert.True(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.SetDesktopDoubleClickEnabled));
        Assert.True(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.TransferForeground));
        Assert.True(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.ExecutePasteChord));

        // ForceRehook is the probe that proves a hung helper came back; SyncHotkeys is a
        // registration round-trip. Short-circuiting either would strand the relay.
        Assert.False(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.ForceRehook));
        Assert.False(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.SyncHotkeys));
        Assert.False(UIAccessRelayService.IsFailFastEligible(UIAccessCommandKind.Shutdown));
    }

    [Fact]
    public void NoResponseCircuitBreaker_TripsAfterThreeTimeoutsInWindow_AndAnyReplyReopens()
    {
        var breaker = new UIAccessNoResponseCircuitBreaker();
        long now = 1_000_000;

        Assert.False(breaker.IsOpen(now));
        Assert.False(breaker.RecordTimeout(now));
        Assert.False(breaker.IsOpen(now));
        Assert.False(breaker.RecordTimeout(now + 3_000));
        Assert.False(breaker.IsOpen(now + 3_000));

        // Third unanswered command inside the window trips it.
        Assert.True(breaker.RecordTimeout(now + 6_000));
        Assert.True(breaker.IsOpen(now + 6_000));
        Assert.True(breaker.IsOpen(now + 6_000 + UIAccessNoResponseCircuitBreaker.OpenMs - 1));
        Assert.False(breaker.IsOpen(now + 6_000 + UIAccessNoResponseCircuitBreaker.OpenMs));

        // While open, more timeouts neither re-trip nor extend the window.
        Assert.False(breaker.RecordTimeout(now + 10_000));
        Assert.False(breaker.IsOpen(now + 6_000 + UIAccessNoResponseCircuitBreaker.OpenMs));

        // A reply (reset) clears both the open state and the timeout history: three fresh
        // timeouts are needed again.
        breaker.Reset();
        Assert.False(breaker.IsOpen(now + 11_000));
        Assert.False(breaker.RecordTimeout(now + 12_000));
        Assert.False(breaker.RecordTimeout(now + 13_000));
        Assert.True(breaker.RecordTimeout(now + 14_000));
    }

    [Fact]
    public void NoResponseCircuitBreaker_TimeoutsSpreadBeyondTheWindowNeverTrip()
    {
        var breaker = new UIAccessNoResponseCircuitBreaker();
        long now = 5_000_000;
        long window = UIAccessNoResponseCircuitBreaker.WindowMs;

        for (int i = 0; i < 6; i++)
        {
            long at = now + i * window;
            Assert.False(breaker.RecordTimeout(at));
            Assert.False(breaker.IsOpen(at));
        }
    }

    [Fact]
    public void RecoveryCooldown_DoublesPerConsecutiveFailedStart_AndCapsAtTenMinutes()
    {
        // First retry keeps the historical 15 s; every further failure in a row doubles it.
        Assert.Equal(15_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(0));
        Assert.Equal(15_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(1));
        Assert.Equal(30_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(2));
        Assert.Equal(60_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(3));
        Assert.Equal(120_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(4));
        Assert.Equal(240_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(5));
        Assert.Equal(480_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(6));
        Assert.Equal(600_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(7));
        Assert.Equal(600_000, UIAccessRelayService.RecoveryRestartCooldownForFailures(int.MaxValue));

        // A 90 s watchdog heartbeat therefore relaunches a persistently failing helper at
        // most once per ten minutes in steady state, not once per heartbeat.
        Assert.True(UIAccessRelayService.RecoveryRestartCooldownForFailures(7) > 90_000);
    }

    [Fact]
    public async Task PermanentlyUnsupportedRelay_RefusesEveryFurtherStartAttempt()
    {
        UIAccessRelayService? previousCurrent = UIAccessRelayService.Current;
        var relay = new UIAccessRelayService($"test_perm_{Guid.NewGuid():N}");
        try
        {
            // What ApplyEarlyHelperExit leaves behind after a helper exit of 11.
            SetField(relay, "_permanentlyUnsupported", true);
            SetField(relay, "_isHelperSupportedAndSigned", true);
            SetField(relay, "_hasAttemptedInitialStart", true);
            SetField(relay, "_lastStartOrDisconnectTicks", 0L);

            Assert.False(await relay.TryStartAsync());
            relay.OnLifecycleRecoveryRequested();
            Assert.False(await relay.TryStartAsync());

            // No start ran: nothing recorded a launch failure and the relay stayed idle.
            Assert.Null(relay.LastFailureReason);
            Assert.False(relay.IsActive);
        }
        finally
        {
            relay.Dispose();
            typeof(UIAccessRelayService)
                .GetProperty(nameof(UIAccessRelayService.Current))!
                .SetValue(null, previousCurrent);
        }
    }

    [Fact]
    public async Task TokenPipeWait_ResolvesOnHelperExit_InsteadOfWaitingOutTheHandshakeBudget()
    {
        // A helper that refuses (trust check, no UIAccess token) exits before it connects the
        // token pipe, so the pipe itself never reports anything.
        using System.Diagnostics.Process refused = StartStandInHelperThatExitsWith(11);
        await using NamedPipeServerStream? tokPipe = UIAccessPlatformInterop.TryCreateExclusiveUIAccessPipe(
            $"DeskBox_UIAccess_Tok_test_{Guid.NewGuid():N}",
            bufferSize: 256,
            outboundOnly: true);
        Assert.NotNull(tokPipe);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        bool connected = await UIAccessPlatformInterop.WaitForTokenPipeClientOrHelperExitAsync(
            tokPipe!,
            refused.Handle,
            budget.Token);

        Assert.False(connected);
        Assert.False(budget.IsCancellationRequested);
        Assert.True(stopwatch.ElapsedMilliseconds < 5_000, $"took {stopwatch.ElapsedMilliseconds} ms");
        Assert.Equal(11, UIAccessPlatformInterop.TryReadProcessExitCode(refused.Handle));
    }

    [Fact]
    public async Task TokenPipeWait_StillResolvesOnARealClient_AndHonoursCancellation()
    {
        string leaf = $"DeskBox_UIAccess_Tok_test_{Guid.NewGuid():N}";
        await using NamedPipeServerStream? tokPipe = UIAccessPlatformInterop.TryCreateExclusiveUIAccessPipe(
            leaf,
            bufferSize: 256,
            outboundOnly: true);
        Assert.NotNull(tokPipe);
        using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();

        // A live "helper": the wait ends on the client's connection, not on the process. The
        // token pipe is outbound-only, so the client just reads.
        Task<bool> waiting = UIAccessPlatformInterop.WaitForTokenPipeClientOrHelperExitAsync(
            tokPipe!,
            self.Handle,
            new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        await using (var client = new NamedPipeClientStream(".", leaf, PipeDirection.In))
        {
            await client.ConnectAsync(5_000);
            Assert.True(await waiting);
            Assert.True(tokPipe.IsConnected);
        }

        // Nothing connects and the caller gives up: the wait ends with the cancellation.
        await using NamedPipeServerStream? idlePipe = UIAccessPlatformInterop.TryCreateExclusiveUIAccessPipe(
            $"DeskBox_UIAccess_Tok_test_{Guid.NewGuid():N}",
            bufferSize: 256,
            outboundOnly: true);
        Assert.NotNull(idlePipe);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UIAccessPlatformInterop.WaitForTokenPipeClientOrHelperExitAsync(idlePipe!, self.Handle, cts.Token));
        Assert.Equal(0, UIAccessPlatformInterop.TryReadProcessExitCode(self.Handle));
    }

    [Fact]
    public void BrokeredHelperLaunch_ReportsAnEarlyRefusalOnTheDefaultShellExecutePath()
    {
        // ShellExecuteExW (AppInfo broker) is the path every non-elevated DeskBox takes; the
        // direct CreateProcess path only serves an elevated host. Both must classify.
        string interop = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Platform/UIAccessPlatformInterop.cs"));
        string shellExecuteSection = Section(
            interop,
            "// 2. AppInfo silent UIAccess broker via ShellExecuteExW",
            "private const int HelperExitPollIntervalMs");
        Assert.Contains("WaitForTokenPipeClientOrHelperExitAsync(tokPipe, hProcess, cancellationToken)", shellExecuteSection, StringComparison.Ordinal);
        Assert.DoesNotContain("tokPipe.WaitForConnectionAsync(", shellExecuteSection, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(shellExecuteSection, "TryReadProcessExitCode(hProcess)"));
        Assert.Contains(
            "return (false, 0, IntPtr.Zero, 0, TryReadExitCodeAfterBrokenStdin(helper));",
            Section(
                interop,
                "// 1. Attempt direct CreateProcess with stdin token delivery first.",
                "// 2. AppInfo silent UIAccess broker via ShellExecuteExW"),
            StringComparison.Ordinal);

        // The relay classifies a refusal carried from either launch path before anything else.
        string relay = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/UIAccess/UIAccessRelayService.cs"));
        string declined = Section(relay, "if (!launched || childPid == 0)", "int? earlyExitCode = await WaitForHelperExitOrConnectionAsync(");
        Assert.Contains("if (helperExitCode != 0)", declined, StringComparison.Ordinal);
        Assert.Contains("ApplyEarlyHelperExit(helperExitCode);", declined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoResponseCircuit_OpensAfterThreeSilentTimeouts_ThenFallsBackAtOnce()
    {
        // End to end through TrySendRequestSync: the helper accepts the frame and never
        // replies. Each user command must wait its own timeout three times, then stop asking.
        UIAccessRelayService? previousCurrent = UIAccessRelayService.Current;
        var relay = new UIAccessRelayService($"test_silent_{Guid.NewGuid():N}");
        string leaf = $"DeskBox_UIAccess_Ipc_test_{Guid.NewGuid():N}";
        await using NamedPipeServerStream? server = UIAccessPlatformInterop.TryCreateExclusiveUIAccessPipe(
            leaf,
            bufferSize: 16 * 1024,
            outboundOnly: false);
        Assert.NotNull(server);
        using var sessionCts = new CancellationTokenSource();
        SetField(relay, "_pipe", server);
        SetField(relay, "_sessionCts", sessionCts);
        SetField(relay, "_isActive", true);

        await using var silentHelper = new NamedPipeClientStream(".", leaf, PipeDirection.InOut);
        try
        {
            // The relay only writes to a connected server pipe; bring it to that state.
            Task serverAccept = server.WaitForConnectionAsync();
            await silentHelper.ConnectAsync(5_000);
            await serverAccept;

            for (int attempt = 1; attempt <= UIAccessNoResponseCircuitBreaker.TripThreshold; attempt++)
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                Assert.False(relay.TryTransferForeground(new IntPtr(0x1234)));
                Assert.True(
                    stopwatch.ElapsedMilliseconds >= 300,
                    $"attempt {attempt} returned after {stopwatch.ElapsedMilliseconds} ms without an answer");
            }

            var open = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(relay.TryTransferForeground(new IntPtr(0x1234)));
            Assert.True(
                open.ElapsedMilliseconds < 200,
                $"circuit open but the command still waited {open.ElapsedMilliseconds} ms");
        }
        finally
        {
            relay.Dispose();
            typeof(UIAccessRelayService)
                .GetProperty(nameof(UIAccessRelayService.Current))!
                .SetValue(null, previousCurrent);
        }
    }

    private static System.Diagnostics.Process StartStandInHelperThatExitsWith(int exitCode)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("exit");
        startInfo.ArgumentList.Add(exitCode.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        var process = new System.Diagnostics.Process();
        process.StartInfo = startInfo;
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("failed to start the stand-in helper");
        }

        if (!process.WaitForExit(10_000))
        {
            process.Kill();
            process.Dispose();
            throw new TimeoutException("the stand-in helper did not exit");
        }

        return process;
    }

    private static int CountOccurrences(string text, string fragment)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }

        return count;
    }

    private static void SetField(object target, string fieldName, object? value) =>
        target.GetType()
            .GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(target, value);

    [Fact]
    public void SearchAndClipboardRelayedHotkeyCallbacks_MarshalBeforeTouchingTheDoubleTapGate()
    {
        string search = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/SearchHotkeyService.cs"));
        string clipboard = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/ClipboardHotkeyService.cs"));

        foreach (string source in new[] { search, clipboard })
        {
            // Pipe-reader-thread entry: capture the tick, enqueue, count a rejected enqueue.
            string relayedEntry = Section(
                source,
                "private void OnRelayedHotkeyFired(bool isReservedHook)",
                "private void ProcessRelayedHotkeyOnUiThread(");
            Assert.Contains("OnRelayedHotkeyFiredCore(isReservedHook, Environment.TickCount64)", relayedEntry, StringComparison.Ordinal);
            Assert.Contains("TryEnqueueOnUiDispatcher(", relayedEntry, StringComparison.Ordinal);
            Assert.Contains("Interlocked.Increment(ref _dispatchFailureSequence)", relayedEntry, StringComparison.Ordinal);
            Assert.DoesNotContain("RecordPressAndShouldTrigger", relayedEntry, StringComparison.Ordinal);
            Assert.DoesNotContain("ReleaseAllModifiers", relayedEntry, StringComparison.Ordinal);
            Assert.DoesNotContain("InvokeAsync", relayedEntry, StringComparison.Ordinal);

            // The queue is the one captured on Attach, never the App global, on the whole
            // relayed path. These two services are not in the LegacyBusinessGlobalAccess
            // budget for it; the file-level ratchet is ModuleBoundaryContractTests.
            Assert.Contains(
                "_dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();",
                Section(source, "public void Attach(IntPtr windowHandle)", "public void Detach()"),
                StringComparison.Ordinal);
            Assert.DoesNotContain("App.UiDispatcherQueue", relayedEntry, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "App.UiDispatcherQueue",
                Section(source, "private void ProcessRelayedHotkeyOnUiThread(", "private void QueueHotkeyInvocation(bool releaseStandardModifiers)"),
                StringComparison.Ordinal);

            // UI-thread callback: gate, then modifier release, then the local path's hand-off.
            string uiCallback = Section(
                source,
                "private void ProcessRelayedHotkeyOnUiThread(",
                "private void QueueHotkeyInvocation(bool releaseStandardModifiers)");
            int gate = uiCallback.IndexOf("GlobalHotkeyService.ShouldPassDoubleTapChordGate(", StringComparison.Ordinal);
            int release = uiCallback.IndexOf("Win32Helper.ReleaseAllModifiers()", StringComparison.Ordinal);
            int handOff = uiCallback.IndexOf("_ = InvokeAsync()", StringComparison.Ordinal);
            Assert.True(gate >= 0, "gate must be evaluated on the UI thread");
            Assert.True(release > gate, "modifiers are released only after the gate passes");
            Assert.True(handOff > release, "invocation is handed off after the release");
        }

        // Each service keeps its own local-path hand-off: Search re-enqueues, Clipboard
        // posts past the current callback.
        Assert.Contains(
            "TryEnqueueOnUiDispatcher(() =>",
            Section(search, "private void ProcessRelayedHotkeyOnUiThread(", "private void QueueHotkeyInvocation(bool releaseStandardModifiers)"),
            StringComparison.Ordinal);
        Assert.Contains(
            "UiDispatch.PostAfterCallback(() => _ = InvokeAsync())",
            Section(clipboard, "private void ProcessRelayedHotkeyOnUiThread(", "private void QueueHotkeyInvocation(bool releaseStandardModifiers)"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAndClipboardRelayedHotkeyCallbacks_RunOnTheCapturedQueue_AndCountAMissingOne()
    {
        Microsoft.UI.Dispatching.DispatcherQueueController controller =
            Microsoft.UI.Dispatching.DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            var queueThreadId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(controller.DispatcherQueue.TryEnqueue(
                () => queueThreadId.TrySetResult(Environment.CurrentManagedThreadId)));
            int uiThreadId = await queueThreadId.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(uiThreadId, Environment.CurrentManagedThreadId);

            var settingsService = new SettingsService();
            settingsService.Settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.Chord;
            settingsService.Settings.Clipboard.ClipboardHotkeyActivationKind = HotkeyActivationKind.Chord;
            LocalizationService localization = TestServices.CreateLocalizationService();

            var searchThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipboardThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var search = new SearchHotkeyService(
                settingsService, localization,
                () => { searchThread.TrySetResult(Environment.CurrentManagedThreadId); return Task.CompletedTask; });
            using var clipboard = new ClipboardHotkeyService(
                settingsService, localization,
                () => { clipboardThread.TrySetResult(Environment.CurrentManagedThreadId); return Task.CompletedTask; });
            SetField(search, "_dispatcherQueue", controller.DispatcherQueue);
            SetField(clipboard, "_dispatcherQueue", controller.DispatcherQueue);

            // Simulate the pipe reader thread (reserved-hook variant: no synthetic key-up).
            InvokeRelayedHotkey(search, isReservedHook: true);
            InvokeRelayedHotkey(clipboard, isReservedHook: true);

            Assert.Equal(uiThreadId, await searchThread.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(uiThreadId, await clipboardThread.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, search.DispatchFailureCount);
            Assert.Equal(0, clipboard.DispatchFailureCount);

            // Without a captured queue the press is counted, not thrown: the relay's pipe
            // reader thread must survive it.
            SetField(search, "_dispatcherQueue", null);
            SetField(clipboard, "_dispatcherQueue", null);
            InvokeRelayedHotkey(search, isReservedHook: true);
            InvokeRelayedHotkey(clipboard, isReservedHook: true);
            Assert.Equal(1, search.DispatchFailureCount);
            Assert.Equal(1, clipboard.DispatchFailureCount);
        }
        finally
        {
            await controller.ShutdownQueueAsync();
        }

        static void InvokeRelayedHotkey(object service, bool isReservedHook) =>
            service.GetType()
                .GetMethod("OnRelayedHotkeyFiredCore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(service, new object[] { isReservedHook, Environment.TickCount64 });
    }

    private static string Section(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"marker not found after start: {endMarker}");
        return source[start..end];
    }

    [Fact]
    public void RegistrationMaintenanceWanted_SkipsHeartbeat_WhenRelayedViaActiveUIAccess()
    {
        UIAccessRelayService? previousCurrent = UIAccessRelayService.Current;
        var relay = new UIAccessRelayService($"test_maint_{Guid.NewGuid():N}");
        try
        {
            var settingsService = new SettingsService();
            settingsService.Settings.Core.GlobalHotkeyEnabled = true;
            settingsService.Settings.Core.GlobalHotkeyActivationKind = HotkeyActivationKind.Chord;
            settingsService.Settings.Core.GlobalHotkeyModifiers = (int)HotkeyModifierKeys.Control;
            settingsService.Settings.Core.GlobalHotkeyKey = (int)Windows.System.VirtualKey.F7;

            settingsService.Settings.Search.SearchHotkeyEnabled = true;
            settingsService.Settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.Chord;
            settingsService.Settings.Search.SearchHotkeyModifiers = (int)(HotkeyModifierKeys.Control | HotkeyModifierKeys.Shift);
            settingsService.Settings.Search.SearchHotkeyKey = (int)Windows.System.VirtualKey.F;

            settingsService.Settings.Clipboard.ClipboardHotkeyEnabled = true;
            settingsService.Settings.Clipboard.ClipboardHotkeyActivationKind = HotkeyActivationKind.Chord;
            settingsService.Settings.Clipboard.ClipboardHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
            settingsService.Settings.Clipboard.ClipboardHotkeyKey = (int)Windows.System.VirtualKey.V;

            LocalizationService localization = TestServices.CreateLocalizationService();
            using var main = new GlobalHotkeyService(settingsService, localization, static () => Task.CompletedTask);
            using var search = new SearchHotkeyService(settingsService, localization, static () => Task.CompletedTask);
            using var clipboard = new ClipboardHotkeyService(settingsService, localization, static () => Task.CompletedTask);

            SetNonPublicField(main, "_windowHandle", new IntPtr(0x1234));
            SetNonPublicField(search, "_windowHandle", new IntPtr(0x1234));
            SetNonPublicField(clipboard, "_windowHandle", new IntPtr(0x1234));
            SetNonPublicField(main, "_isSubclassInstalled", true);
            SetNonPublicField(main, "_isRegistered", true);
            SetNonPublicField(main, "_usesUIAccessRelay", true);
            SetNonPublicField(search, "_usesUIAccessRelay", true);
            SetNonPublicField(clipboard, "_usesUIAccessRelay", true);

            // While relay is inactive, chord maintenance remains wanted so local fallback stays alive.
            Assert.False(UIAccessRelayService.IsRelayActive);
            Assert.True(((IHookRegistrationMaintenanceTarget)main).RegistrationMaintenanceWanted);
            Assert.True(((IHookRegistrationMaintenanceTarget)search).RegistrationMaintenanceWanted);
            Assert.True(((IHookRegistrationMaintenanceTarget)clipboard).RegistrationMaintenanceWanted);

            // A live relay can have lost only the main slot. It must still be repaired.
            SetNonPublicField(relay, "_isActive", true);
            Assert.True(UIAccessRelayService.IsRelayActive);
            SetNonPublicField(relay, "_activeSlotsBitmask", (byte)0b110);
            Assert.False(main.IsRegistered);
            Assert.True(((IHookRegistrationMaintenanceTarget)main).RegistrationMaintenanceWanted);

            // Once all slots are active, none should be re-registered by a periodic heartbeat.
            SetNonPublicField(relay, "_activeSlotsBitmask", (byte)0b111);
            Assert.True(main.IsRegistered);
            Assert.False(((IHookRegistrationMaintenanceTarget)main).RegistrationMaintenanceWanted);
            Assert.False(((IHookRegistrationMaintenanceTarget)search).RegistrationMaintenanceWanted);
            Assert.False(((IHookRegistrationMaintenanceTarget)clipboard).RegistrationMaintenanceWanted);
            SetNonPublicField(main, "_isSubclassInstalled", false);
            SetNonPublicField(relay, "_activeSlotsBitmask", (byte)0);
            Assert.False(((IHookRegistrationMaintenanceTarget)main).RegistrationMaintenanceWanted);
        }
        finally
        {
            relay.Dispose();
            typeof(UIAccessRelayService)
                .GetProperty(nameof(UIAccessRelayService.Current))!
                .SetValue(null, previousCurrent);
        }

        static void SetNonPublicField(object target, string fieldName, object? value) =>
            target.GetType()
                .GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(target, value);
    }
}

file static class ConcurrentQueueTestExtensions
{
    public static bool EnqueueAndReturnTrue(this ConcurrentQueue<Action> queue, Action item)
    {
        queue.Enqueue(item);
        return true;
    }
}

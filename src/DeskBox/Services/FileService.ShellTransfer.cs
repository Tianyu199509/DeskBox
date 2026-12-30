using DeskBox.Helpers;
using DeskBox.Platform;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DeskBox.Services;

public sealed partial class FileService
{
    private const uint ShellFileOperationNoConfirmMakeDirectory = 0x0200;
    private const uint ShellFileOperationRenameOnCollision = 0x0008;
    private const uint ShellFileOperationShowElevationPrompt = 0x00040000;
    private const uint ShellFileOperationPreserveFileExtensions = 0x00200000;

    internal static uint ResolveShellTransferFlags(bool keepBoth, bool showElevationPrompt) =>
        ShellFileOperationNoConfirmMakeDirectory |
        (keepBoth ? ShellFileOperationRenameOnCollision | ShellFileOperationPreserveFileExtensions : 0u) |
        (showElevationPrompt ? ShellFileOperationShowElevationPrompt : 0u);
    private const uint ClsContextInProcessServer = 0x1;
    private const uint CoInitApartmentThreaded = 0x2;
    private const uint CoInitDisableOle1Dde = 0x4;
    private const uint ShellStaCoInitFlags = CoInitApartmentThreaded | CoInitDisableOle1Dde;
    private const uint ShellDisplayNameFileSystemPath = 0x80058000;
    private const uint TransferSourceDeleteRecycleIfPossible = 0x0080;
    private const int ErrorCancelledHResult = unchecked((int)0x800704C7);
    private const int CopyEngineUserCancelledHResult = unchecked((int)0x80270000);
    private const int CopyEngineRecycleBinNotFoundHResult = unchecked((int)0x8027000A);
    private const int CopyEngineNotHandledHResult = 0x00270003;
    private const int CopyEngineUserIgnoredHResult = 0x00270005;
    private const int CopyEnginePendingHResult = 0x00270007;
    private const int MaxShellPreExistingTargetFiles = 8192;
    private static readonly Guid s_fileOperationClassId =
        new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid s_fileOperationInterfaceId =
        new("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8");
    private static readonly Guid s_shellItemInterfaceId =
        new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    // Feedback 455 / 1443: a wedged IFileOperation used to hang its dedicated STA
    // thread forever — the import card stayed pending and only killing the
    // process recovered. Use COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE
    // so ole32 never creates a hidden OleMainThreadWndClass DDE window on a
    // non-pumping worker thread, and disable idle thread pooling (TimeSpan.Zero)
    // so each IFileOperation runs in a clean STA apartment that tears down COM
    // and ExplorerFrame hidden singletons immediately upon completion.
    private static readonly BoundedStaOperationRunner s_shellTransferRunner =
        new(
            maxConcurrency: 4,
            maxQueued: 8,
            queueTimeout: TimeSpan.FromSeconds(10),
            threadName: "DeskBox Windows File Operation",
            coInitializationFlags: BoundedStaOperationRunner.DefaultCoInitializationFlags,
            idleKeepAlive: TimeSpan.Zero);

    /// <summary>
    /// Pre-start liveness budget before <c>IFileOperation</c> delivers its first
    /// progress-sink callback (<c>StartOperations</c>, <c>Pre*Item</c>, or
    /// <c>PauseTimer</c>). Healthy Shell item binding and operation startup
    /// finish in well under a second; failing fast at 10s avoids freezing the
    /// user for 45s when Win10 Shell extensions or broken link resolution wedge
    /// before any item transfer starts (#1443).
    /// </summary>
    private static readonly TimeSpan InteractiveShellStartupTimeout =
        TimeSpan.FromSeconds(10);

    /// <summary>
    /// Inactivity budget for user-driven shell transfers (drag-in import,
    /// elevated drop) once the operation has started. A healthy interactive
    /// transfer finishes in ~300ms; a legitimate large one keeps the sink
    /// talking, so prolonged total silence is the verdict "wedged", not "slow".
    /// The budget stays well above the documented UpdateProgress cadence for an
    /// actively copying item so slow media (single large file on a lagging disk)
    /// is never falsely abandoned — a wrong abandonment risks a duplicate file
    /// once the zombie transfer still completes and the user retries.
    /// </summary>
    private static readonly TimeSpan InteractiveShellTransferInactivityTimeout =
        TimeSpan.FromSeconds(45);

    /// <summary>
    /// Reserved tier for headless bulk transfers: none exist on this engine
    /// today (background batches run the managed engine), the constant keeps
    /// the interactive/headless split explicit if one is added.
    /// </summary>
    private static readonly TimeSpan HeadlessShellTransferInactivityTimeout =
        TimeSpan.FromSeconds(60);

    private static long s_transferSequence;
    internal Func<IntPtr, ShellTransferInteraction?>? BeginShellInteraction { get; set; }

    // Win10 restores the drag source's activation on DropCompleted. If
    // CopyEngine already has a conflict prompt open, that source covers it.
    // Check only the matching local gesture on the existing preflight worker.
    internal static Task? GetConflictSourceRelease(
        IReadOnlyList<TransferOperation> operations, bool isWindows11OrLater,
        IntPtr ownerWindowHandle, bool keepBoth, CancellationToken cancellationToken)
    {
        if (isWindows11OrLater || ownerWindowHandle == IntPtr.Zero || keepBoth ||
            !ActiveDeskBoxDragRegistry.HasActiveDrag)
            return null;

        Task? released = ActiveDeskBoxDragRegistry.GetSourceRelease(
            operations.Select(static operation => operation.SourcePath).ToArray());
        if (released is null || released.IsCompleted) return null;
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.Exists(operation.DestinationPath)) return released;
        }

        return null;
    }

    private async Task<IReadOnlyList<FileTransferResult>>
        ExecuteModernShellTransferPlanAsync(
            IReadOnlyList<TransferOperation> operations,
            bool move,
            IntPtr ownerWindowHandle,
            IProgress<FileTransferProgress>? progress,
            CancellationToken cancellationToken,
            bool keepBoth = false,
            Action<FileTransferResult>? itemCompleted = null,
            bool showElevationPrompt = false,
            FileTransferSessionLease? activeSessionLease = null)
    {
        if (operations.Count == 0)
        {
            activeSessionLease?.Dispose();
            return [];
        }

        long transferId = Interlocked.Increment(ref s_transferSequence);
        bool leaseTransferredToSta = false;
        try
        {
            Task? sourceRelease = null;
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSafeDirectoryTransfers(operations, allowShellLinkDelegation: true);
                foreach (TransferOperation operation in operations)
                {
                    string? destinationDirectory = Path.GetDirectoryName(
                        operation.DestinationPath);
                    if (!string.IsNullOrWhiteSpace(destinationDirectory))
                    {
                        Directory.CreateDirectory(destinationDirectory);
                    }
                }
                sourceRelease = GetConflictSourceRelease(operations,
                    WindowsCompatibilityService.IsWindows11OrLater,
                    ownerWindowHandle, keepBoth, cancellationToken);
            }, cancellationToken);

            using var windowScope = ownerWindowHandle != IntPtr.Zero
                ? BeginShellInteraction?.Invoke(ownerWindowHandle) : null;
            // Never bind Win10 Shell UI to a widget HWND or wait synchronously
            // in a drop callback. Some providers keep the source alive until
            // the target completes, so a missing release must not stall a drop.
            if (sourceRelease is { IsCompleted: false })
            {
                var handoff = Stopwatch.StartNew();
                try
                {
                    await sourceRelease.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
                }
                catch (TimeoutException) { }
                cancellationToken.ThrowIfCancellationRequested();
                App.Log($"[FileTransfer] id={transferId} stage=conflict-handoff " +
                    $"released={sourceRelease.IsCompleted} elapsedMs={handoff.ElapsedMilliseconds}");
            }
            progress?.Report(CreateShellProgress(
                FileTransferPhase.DelegatedToShell,
                operations.Count,
                completedItems: 0));

            var stopwatch = Stopwatch.StartNew();
            App.Log(
                $"[FileTransfer] Windows shell transfer start id={transferId} " +
                $"count={operations.Count} move={move} " +
                $"owner=0x{ownerWindowHandle.ToInt64():X}");

            ShellTransferOutcome outcome;
            try
            {
#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
                if (AotShellMoveFixture.TryCaptureModernTransfer(
                        operations.Select(operation => new FileTransferPlan(
                            operation.SourcePath,
                            operation.DestinationPath)).ToArray(),
                        ownerWindowHandle,
                        out bool proceedWithRealEngine))
                {
                    if (!proceedWithRealEngine)
                    {
                        // Simulated persistence modes (partial / cancel /
                        // watchdog-abandoned-but-completed) surface through the
                        // engine's own typed outcomes; the catches below give
                        // them the same progress phases as real failures.
                        AotShellMoveFixture.ThrowSimulatedModernOutcome(
                            operations.Select(operation => new FileTransferPlan(
                                operation.SourcePath,
                                operation.DestinationPath)).ToArray());
                    }
                }
#endif
                leaseTransferredToSta = true;
                outcome = await RunShellTransferOnStaThreadAsync(
                    transferId, operations,
                    move,
                    ownerWindowHandle,
                    cancellationToken, keepBoth, itemCompleted, showElevationPrompt,
                    activeSessionLease, windowScope);
            }
            catch (OperationCanceledException)
            {
                progress?.Report(CreateShellProgress(
                    FileTransferPhase.Canceled,
                    operations.Count,
                    completedItems: 0));
                throw;
            }
            catch (StaOperationAbandonedException)
            {
                progress?.Report(CreateShellProgress(
                    FileTransferPhase.Failed,
                    operations.Count,
                    completedItems: 0));
                App.Log(
                    $"[FileTransfer] Windows shell transfer abandoned by the " +
                    $"watchdog count={operations.Count} move={move} " +
                    $"owner=0x{ownerWindowHandle.ToInt64():X} " +
                    $"elapsedMs={stopwatch.ElapsedMilliseconds}; session lease " +
                    $"remains held until the wedged STA worker exits so concurrent " +
                    $"retries cannot race the active Shell operation.");
                throw;
            }
            catch
            {
                progress?.Report(CreateShellProgress(
                    FileTransferPhase.Failed,
                    operations.Count,
                    completedItems: 0));
                throw;
            }

            bool shellReportedFailure =
                outcome.PerformHResult < 0 ||
                outcome.FinishHResult < 0 ||
                outcome.FailedItemCount > 0;
            bool shellCanceled =
                (outcome.Aborted && (outcome.SkippedSourcePaths.Count == 0 || outcome.UnaccountedOperationCount > 0)) ||
                outcome.PerformHResult == ErrorCancelledHResult ||
                outcome.PerformHResult == CopyEngineUserCancelledHResult ||
                outcome.FinishHResult == ErrorCancelledHResult ||
                outcome.FinishHResult == CopyEngineUserCancelledHResult ||
                cancellationToken.IsCancellationRequested;
            IReadOnlyList<FileTransferResult> completedResults =
                ReconcileShellTransferResults(
                    operations,
                    outcome.CompletedResults,
                    move);
            NotifyCompletedMoveShellViews(operations, completedResults, move);

            App.Log(
                $"[FileTransfer] Windows shell transfer returned id={transferId} " +
                $"count={operations.Count} completed={completedResults.Count} " +
                $"skipped={outcome.SkippedSourcePaths.Count} unaccounted={outcome.UnaccountedOperationCount} " +
                $"move={move} aborted={outcome.Aborted} " +
                $"failedItems={outcome.FailedItemCount} " +
                $"performHr=0x{outcome.PerformHResult:X8} " +
                $"finishHr=0x{outcome.FinishHResult:X8} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");

            if (shellCanceled)
            {
                progress?.Report(CreateShellProgress(
                    FileTransferPhase.Canceled,
                    operations.Count,
                    completedResults.Count));
                throw new FileTransferCanceledException(
                    completedResults,
                    cancellationToken);
            }

            if (shellReportedFailure ||
                outcome.HasIncompleteDirectoryOperation ||
                outcome.UnaccountedOperationCount > 0)
            {
                progress?.Report(CreateShellProgress(
                    FileTransferPhase.Failed,
                    operations.Count,
                    completedResults.Count));
                Exception? innerException = GetShellFailureException(outcome);
                throw new FileTransferPartialFailureException(
                    completedResults,
                    innerException);
            }

            progress?.Report(CreateShellProgress(
                FileTransferPhase.Completed,
                operations.Count,
                completedResults.Count));
#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
            AotShellMoveFixture.RecordModernRealCompletion(
                operations.Select(operation => new FileTransferPlan(
                    operation.SourcePath,
                    operation.DestinationPath)).ToArray(),
                completedResults.Count);
#endif
            return new FileTransferBatchResult(completedResults, outcome.SkippedSourcePaths);
        }
        catch (Exception error)
        {
            App.Log($"[FileTransfer] id={transferId} stage=interrupted type={error.GetType().Name} hr=0x{error.HResult:X8}");
            throw;
        }
        finally
        {
            if (!leaseTransferredToSta)
            {
                activeSessionLease?.Dispose();
            }
        }
    }

    private static FileTransferProgress CreateShellProgress(
        FileTransferPhase phase,
        int totalItems,
        int completedItems)
    {
        return new FileTransferProgress(
            phase,
            CurrentItemName: null,
            completedItems,
            totalItems,
            BytesTransferred: 0,
            TotalBytes: null,
            BytesPerSecond: null,
            EstimatedRemaining: null);
    }

    private static Exception? GetShellFailureException(
        ShellTransferOutcome outcome)
    {
        int hresult = outcome.PerformHResult < 0
            ? outcome.PerformHResult
            : outcome.FinishHResult < 0
                ? outcome.FinishHResult
                : outcome.FirstFailedItemHResult;
        return hresult < 0 && hresult != ErrorCancelledHResult
            ? Marshal.GetExceptionForHR(hresult)
            : null;
    }

    internal static void NotifyCompletedMoveShellViews(
        IReadOnlyList<TransferOperation> plannedOperations,
        IReadOnlyList<FileTransferResult> completedResults,
        bool move,
        bool notifyShellDirectories = true)
    {
        if (!move || completedResults.Count == 0)
        {
            return;
        }

        var plannedBySource = new Dictionary<string, TransferOperation>(
            plannedOperations.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (TransferOperation op in plannedOperations)
        {
            plannedBySource.TryAdd(op.SourcePath, op);
        }

        var completedOps = new List<TransferOperation>(completedResults.Count);
        var desktopCandidates = new List<(string SourcePath, string DestinationPath, bool WasDirectory)>(
            completedResults.Count);
        foreach (FileTransferResult result in completedResults)
        {
            if (File.Exists(result.SourcePath) || Directory.Exists(result.SourcePath))
            {
                continue;
            }

            bool wasDirectory = plannedBySource.TryGetValue(result.SourcePath, out TransferOperation? planned)
                ? planned.SourceIsDirectory
                : Directory.Exists(result.DestinationPath);
            completedOps.Add(new TransferOperation(result.SourcePath, result.DestinationPath, wasDirectory));
            desktopCandidates.Add((result.SourcePath, result.DestinationPath, wasDirectory));
        }

        if (completedOps.Count == 0)
        {
            return;
        }

        if (notifyShellDirectories)
        {
            NotifyShellDirectoriesUpdated(completedOps, move: true);
        }

        DesktopIconPositionInterop.NotifyMovedOffRealDesktopIfNeeded(desktopCandidates);
    }

    internal static IReadOnlyList<FileTransferResult>
        ReconcileShellTransferResults(
            IReadOnlyList<TransferOperation> operations,
            IReadOnlyList<FileTransferResult> reportedResults,
            bool move)
    {
        var topLevelResults = new Dictionary<string, FileTransferResult>(
            StringComparer.OrdinalIgnoreCase);
        var partialNestedByOperation = new Dictionary<string, List<FileTransferResult>>(
            StringComparer.OrdinalIgnoreCase);
        var operationsBySource = new Dictionary<string, TransferOperation>(
            operations.Count,
            StringComparer.OrdinalIgnoreCase);
        List<TransferOperation>? directoryOperations = null;
        foreach (TransferOperation op in operations)
        {
            operationsBySource.TryAdd(op.SourcePath, op);
            if (op.SourceIsDirectory)
            {
                directoryOperations ??= [];
                directoryOperations.Add(op);
            }
        }

        foreach (FileTransferResult result in reportedResults)
        {
            if (move && !IsCompletedShellMove(result.SourcePath, result.DestinationPath))
            {
                continue;
            }

            if (operationsBySource.TryGetValue(result.SourcePath, out TransferOperation? exactOp))
            {
                topLevelResults[exactOp.SourcePath] = result;
                continue;
            }

            TransferOperation? parentDirOp = null;
            if (directoryOperations is not null)
            {
                for (int i = 0; i < directoryOperations.Count; i++)
                {
                    if (IsStrictDescendantPath(result.SourcePath, directoryOperations[i].SourcePath))
                    {
                        parentDirOp = directoryOperations[i];
                        break;
                    }
                }
            }
            if (parentDirOp is not null)
            {
                if (!partialNestedByOperation.TryGetValue(parentDirOp.SourcePath, out List<FileTransferResult>? list))
                {
                    list = [];
                    partialNestedByOperation[parentDirOp.SourcePath] = list;
                }

                list.Add(result);
            }
        }

        // Only Shell receipts establish success. Existing files (even with
        // matching sizes) cannot distinguish Skip from Replace, and a missing
        // source cannot recover the actual destination or overwrite metadata.

        var ordered = new List<FileTransferResult>(operations.Count);
        foreach (TransferOperation operation in operations)
        {
            if (topLevelResults.TryGetValue(operation.SourcePath, out FileTransferResult? topResult))
            {
                ordered.Add(topResult);
            }
            else if (partialNestedByOperation.TryGetValue(operation.SourcePath, out List<FileTransferResult>? nestedResults))
            {
                ordered.AddRange(nestedResults);
            }
        }

        return ordered;
    }

    private static bool IsStrictDescendantPath(string candidatePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        string trimmedDir = Path.TrimEndingDirectorySeparator(directoryPath);
        if (candidatePath.Length <= trimmedDir.Length + 1 ||
            !candidatePath.StartsWith(trimmedDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        char separator = candidatePath[trimmedDir.Length];
        return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
    }

    internal static bool IsCompletedShellCopy(
        string sourcePath,
        string destinationPath)
    {
        if (File.Exists(sourcePath) && File.Exists(destinationPath))
        {
            try
            {
                return new FileInfo(sourcePath).Length ==
                       new FileInfo(destinationPath).Length;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return Directory.Exists(sourcePath) &&
               Directory.Exists(destinationPath);
    }

    private static async Task<ShellTransferOutcome> RunShellTransferOnStaThreadAsync(
        long transferId, IReadOnlyList<TransferOperation> operations,
        bool move,
        IntPtr ownerWindowHandle,
        CancellationToken cancellationToken,
        bool keepBoth,
        Action<FileTransferResult>? itemCompleted,
        bool showElevationPrompt,
        FileTransferSessionLease? activeSessionLease = null,
        ShellTransferInteraction? windowScope = null)
    {
        // Interactive by construction: every caller of the modern Shell
        // engine is a user-driven transfer with an owner window.
        var watchdog = new StaOperationWatchdog(
            InteractiveShellTransferInactivityTimeout,
            startupTimeout: InteractiveShellStartupTimeout) { WindowScope = windowScope };
        StaOperationResult<ShellTransferOutcome> result =
            await RunStaTransferWithLeaseRetentionAsync(
                s_shellTransferRunner,
                watchdog,
                activeSessionLease,
                () => ExecuteShellTransferOnCurrentThread(
                    transferId, operations,
                    move,
                    ownerWindowHandle,
                    cancellationToken,
                    keepBoth,
                    itemCompleted,
                    watchdog,
                    showElevationPrompt),
                cancellationToken).ConfigureAwait(false);
        if (!result.Started)
        {
            // Admission or queue timeout: nothing ran, nothing completed.
            // Retryable by the user once the in-flight transfers drain.
            throw new FileTransferPartialFailureException(
                [],
                new IOException(
                    "The Windows file operation engine was busy; the " +
                    "transfer was not started (queueWaitMs=" +
                    $"{(long)result.QueueWait.TotalMilliseconds})."));
        }

        return result.Value!;
    }

    /// <summary>
    /// Runs an STA transfer operation while binding <paramref name="activeSessionLease"/>
    /// to the worker thread's actual exit. When the watchdog abandons a wedged
    /// STA worker (<see cref="StaOperationAbandonedException"/>), the lease is NOT
    /// disposed on caller unwind — it stays held in <see cref="FileTransferSessionRegistry"/>
    /// until the abandoned STA worker genuinely finishes, preventing concurrent
    /// user retries from racing an active Shell <c>IFileOperation</c> (FL-11/D5).
    /// </summary>
    internal static async Task<StaOperationResult<T>> RunStaTransferWithLeaseRetentionAsync<T>(
        BoundedStaOperationRunner runner,
        StaOperationWatchdog watchdog,
        FileTransferSessionLease? activeSessionLease,
        Func<T> operation,
        CancellationToken cancellationToken)
    {
        bool abandoned = false;
        try
        {
            return await runner.RunAsync(
                () =>
                {
                    try
                    {
                        return operation();
                    }
                    finally
                    {
                        activeSessionLease?.Dispose();
                    }
                },
                cancellationToken,
                watchdog).ConfigureAwait(false);
        }
        catch (StaOperationAbandonedException)
        {
            abandoned = true;
            throw;
        }
        finally
        {
            if (!abandoned)
            {
                activeSessionLease?.Dispose();
            }
        }
    }

    internal static bool ShouldAllowShellOwnerWindow(
        bool isWindow,
        bool isVisible,
        bool isCloaked,
        int extendedStyle,
        bool ownedByDesktopIconLayer,
        IntPtr ownerParent) =>
        isWindow &&
        isVisible &&
        !isCloaked &&
        (extendedStyle & Win32Helper.WS_EX_NOACTIVATE) == 0 &&
        !ownedByDesktopIconLayer &&
        ownerParent == IntPtr.Zero;

    /// <summary>
    /// Validates whether a candidate HWND can safely parent cross-thread
    /// <c>IFileOperation</c> UI from a background STA thread (#1443).
    /// DeskBox widget hosts rest with <c>WS_EX_NOACTIVATE</c> and attach their
    /// <c>GWLP_HWNDPARENT</c> to Explorer's <c>SHELLDLL_DefView</c> (and can be
    /// hidden mid-operation by desktop double-click). Passing such a handle to
    /// <c>SetOwnerWindow</c> creates a 3-thread cross-process owner chain that
    /// can wedge Win10 CopyEngine dialog parenting; downgrading to
    /// <see cref="IntPtr.Zero"/> lets CopyEngine present top-level dialogs safely.
    /// </summary>
    internal static IntPtr SanitizeShellOwnerWindow(IntPtr candidateOwner)
    {
        if (candidateOwner == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            bool isWindow = Win32Helper.IsWindow(candidateOwner);
            if (!isWindow)
            {
                return IntPtr.Zero;
            }

            bool isVisible = Win32Helper.IsWindowVisible(candidateOwner);
            bool isCloaked = Win32Helper.IsWindowCloaked(candidateOwner);
            int extendedStyle = Win32Helper.GetWindowLong(
                candidateOwner,
                Win32Helper.GWL_EXSTYLE);
            bool ownedByDesktopIconLayer =
                WidgetLayerService.IsWindowOwnedByDesktopIconLayer(candidateOwner);
            IntPtr ownerParent = Win32Helper.GetWindowLongPtr(
                candidateOwner,
                Win32Helper.GWLP_HWNDPARENT);
            return ShouldAllowShellOwnerWindow(
                    isWindow,
                    isVisible,
                    isCloaked,
                    extendedStyle,
                    ownedByDesktopIconLayer,
                    ownerParent)
                ? candidateOwner
                : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static ShellTransferOutcome ExecuteShellTransferOnCurrentThread(
        long transferId, IReadOnlyList<TransferOperation> operations,
        bool move,
        IntPtr ownerWindowHandle,
        CancellationToken cancellationToken,
        bool keepBoth,
        Action<FileTransferResult>? itemCompleted,
        StaOperationWatchdog watchdog,
        bool showElevationPrompt)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int initializeResult = FileOperationNativeMethods.CoInitializeEx(
            IntPtr.Zero,
            ShellStaCoInitFlags);
        ThrowForShellHResult(initializeResult, cancellationToken);
        bool uninitialize = initializeResult >= 0;
        IFileOperationNative? fileOperation = null;
        var retainedShellItems = new List<IntPtr>(operations.Count * 2);
        uint adviseCookie = 0;
        var sink = new ShellFileOperationProgressSink(
            operations,
            cancellationToken, itemCompleted, move, watchdog);
        try
        {
            Guid classId = s_fileOperationClassId;
            Guid interfaceId = s_fileOperationInterfaceId;
            ThrowForShellHResult(
                FileOperationNativeMethods.CoCreateInstance(
                    ref classId,
                    IntPtr.Zero,
                    ClsContextInProcessServer,
                    ref interfaceId,
                    out IntPtr operationPointer),
                cancellationToken);

            fileOperation = new IFileOperationNative(operationPointer);
            ThrowForShellHResult(
                fileOperation.Advise(sink, out adviseCookie),
                cancellationToken);
            // Staging is progress too: slow Shell item creation (network
            // paths, offline shells) must keep the watchdog calm.
            watchdog.Pulse();
            // Deliberately no FOF_ALLOWUNDO / FOFX_ADDUNDORECORD here
            // (decision 2026-10-13): DeskBox owns undo through its own
            // receipts and history entries. Adding shell undo records would
            // let Explorer's Ctrl+Z race the in-app undo and diverge state.
            // FOF_ALLOWUNDO stays reserved for the delete-to-recycle-bin
            // channel, where it means "recycle" rather than "undo record".
            // Pinned by ShellDialogDelegationContractTests.
            ThrowForShellHResult(
                fileOperation.SetOperationFlags(
                    ResolveShellTransferFlags(keepBoth, showElevationPrompt)),
                cancellationToken);
            // Win10 CopyEngine can join the worker STA to a widget which
            // returns to the desktop owner band mid-operation.
            ownerWindowHandle = WindowsCompatibilityService.IsWindows11OrLater
                ? SanitizeShellOwnerWindow(ownerWindowHandle) : IntPtr.Zero;
            App.Log($"[FileTransfer] id={transferId} stage=sta owner=0x{ownerWindowHandle:X}");
            if (ownerWindowHandle != IntPtr.Zero)
            {
                ThrowForShellHResult(
                    fileOperation.SetOwnerWindow(ownerWindowHandle),
                    cancellationToken);
            }

            foreach (TransferOperation operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (move) operation.ValidateReplay();
                else operation.ValidateSource(move: false);
                IntPtr sourceItem = CreateShellItem(
                    operation.SourcePath,
                    cancellationToken);
                IntPtr destinationFolderItem = CreateShellItem(
                    Path.GetDirectoryName(operation.DestinationPath)!,
                    cancellationToken);
                retainedShellItems.Add(sourceItem);
                retainedShellItems.Add(destinationFolderItem);
                string destinationName = Path.GetFileName(
                    operation.DestinationPath);
                int queueResult = move
                    ? fileOperation.MoveItem(
                        sourceItem,
                        destinationFolderItem,
                        destinationName,
                        IntPtr.Zero)
                    : fileOperation.CopyItem(
                        sourceItem,
                        destinationFolderItem,
                        destinationName,
                        IntPtr.Zero);
                ThrowForShellHResult(queueResult, cancellationToken);
                watchdog.Pulse();
            }

            watchdog.Pulse();
            sink.CapturePreExistingDestinationState();
            App.Log($"[FileTransfer] id={transferId} stage=perform");
            int performResult = fileOperation.PerformOperations();
            App.Log($"[FileTransfer] id={transferId} stage=returned hr=0x{performResult:X8}");
            int abortedResult = fileOperation.GetAnyOperationsAborted(
                out bool aborted);
            if (abortedResult < 0 && performResult >= 0)
            {
                performResult = abortedResult;
            }

            (IReadOnlyList<FileTransferResult> completedResults, bool hasIncompleteDir, int unaccounted) =
                sink.BuildCompletedResults();
            return new ShellTransferOutcome(
                completedResults,
                hasIncompleteDir,
                aborted,
                performResult,
                sink.FinishHResult,
                sink.FailedItemCount,
                sink.FirstFailedItemHResult,
                sink.SkippedSourcePaths,
                unaccounted);
        }
        finally
        {
            if (fileOperation is not null && adviseCookie != 0)
            {
                try
                {
                    _ = fileOperation.Unadvise(adviseCookie);
                }
                catch
                {
                }
            }

            foreach (IntPtr shellItem in retainedShellItems)
            {
                Marshal.Release(shellItem);
            }

            if (fileOperation is not null)
            {
                fileOperation.Dispose();
            }

            GC.KeepAlive(sink);
            if (uninitialize)
            {
                FileOperationNativeMethods.CoUninitialize();
            }
        }
    }

    private static IntPtr CreateShellItem(
        string path,
        CancellationToken cancellationToken)
    {
        Guid interfaceId = s_shellItemInterfaceId;
        int hr = FileOperationNativeMethods.SHCreateItemFromParsingName(
            path,
            IntPtr.Zero,
            ref interfaceId,
            out IntPtr shellItem);
        if (hr < 0 &&
            path.Length >= 240 &&
            !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            string extendedPath = path.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + path[2..]
                : @"\\?\" + path;
            hr = FileOperationNativeMethods.SHCreateItemFromParsingName(
                extendedPath,
                IntPtr.Zero,
                ref interfaceId,
                out shellItem);
        }

        ThrowForShellHResult(hr, cancellationToken);
        return shellItem;
    }

    private static void ThrowForShellHResult(
        int hresult,
        CancellationToken cancellationToken)
    {
        if (hresult >= 0)
        {
            return;
        }

        if (hresult == ErrorCancelledHResult ||
            cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        Marshal.ThrowExceptionForHR(hresult);
    }

    private static string? TryGetShellItemPath(IntPtr item)
    {
        if (item == IntPtr.Zero)
        {
            return null;
        }

        IntPtr pathPointer = IntPtr.Zero;
        try
        {
            int result = IFileOperationNative.GetDisplayName(item,
                ShellDisplayNameFileSystemPath,
                out pathPointer);
            return result >= 0 && pathPointer != IntPtr.Zero
                ? Marshal.PtrToStringUni(pathPointer)
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pathPointer != IntPtr.Zero)
            {
                FileOperationNativeMethods.CoTaskMemFree(pathPointer);
            }
        }
    }

    private sealed record ShellTransferOutcome(
        IReadOnlyList<FileTransferResult> CompletedResults,
        bool HasIncompleteDirectoryOperation,
        bool Aborted,
        int PerformHResult,
        int FinishHResult,
        int FailedItemCount,
        int FirstFailedItemHResult,
        IReadOnlySet<string> SkippedSourcePaths,
        int UnaccountedOperationCount);

    internal sealed record ShellDeleteItemFailure(
        string Path,
        int HResult);

    internal sealed record ShellDeleteOutcome(
        IReadOnlySet<string> DeletedPaths,
        IReadOnlySet<string> RecycledPaths,
        IReadOnlySet<string> PermanentlyDeletedPaths,
        IReadOnlyList<ShellDeleteItemFailure> Failures,
        bool Canceled,
        int PerformHResult)
    {
        internal IReadOnlyDictionary<string, string> RecycleLocations { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static ShellDeleteOutcome ExecuteShellDeleteOnStaThread(
        IReadOnlyList<string> existingPaths,
        IntPtr ownerWindowHandle,
        uint operationFlags,
        bool allowUndo,
        ManagedFolderCloseTarget? managedFolder, Func<string, bool>? verifyBeforeRecycle,
        FileTransferSessionRegistry? recycleSessions)
    {
        bool interactive = ownerWindowHandle != IntPtr.Zero;
        var watchdog = new StaOperationWatchdog(
            interactive
                ? InteractiveShellTransferInactivityTimeout
                : HeadlessShellTransferInactivityTimeout,
            startupTimeout: interactive
                ? InteractiveShellStartupTimeout
                : null);
        StaOperationResult<ShellDeleteOutcome> result =
            s_shellTransferRunner.RunAsync(
                () =>
                {
                    // The STA can outlive the caller when a Shell provider
                    // stalls. Only the worker may relinquish the batch.
                    using var lease = recycleSessions?.BeginRecycle(existingPaths);
                    return ExecuteShellDeleteOnCurrentThread(
                        existingPaths,
                        ownerWindowHandle,
                        operationFlags,
                        interactive,
                        allowUndo,
                        watchdog,
                        managedFolder, verifyBeforeRecycle);
                },
                CancellationToken.None,
                watchdog).GetAwaiter().GetResult();
        if (!result.Started)
        {
            throw new IOException(
                "The Windows file operation engine was busy; the delete " +
                "was not started (queueWaitMs=" +
                $"{(long)result.QueueWait.TotalMilliseconds}).");
        }

        return result.Value!;
    }

    private static ShellDeleteOutcome ExecuteShellDeleteOnCurrentThread(
        IReadOnlyList<string> existingPaths,
        IntPtr ownerWindowHandle,
        uint operationFlags,
        bool interactive,
        bool allowUndo,
        StaOperationWatchdog watchdog,
        ManagedFolderCloseTarget? managedFolder, Func<string, bool>? verifyBeforeRecycle)
    {
        int initializeResult = FileOperationNativeMethods.CoInitializeEx(
            IntPtr.Zero,
            ShellStaCoInitFlags);
        ThrowForShellHResult(initializeResult, CancellationToken.None);
        bool uninitialize = initializeResult >= 0;
        IFileOperationNative? fileOperation = null;
        var retainedShellItems = new List<IntPtr>(existingPaths.Count);
        uint adviseCookie = 0;
        var sink = new ShellDeleteProgressSink(
            existingPaths,
            interactive,
            allowUndo,
            watchdog, verifyBeforeRecycle);
        try
        {
            Guid classId = s_fileOperationClassId;
            Guid interfaceId = s_fileOperationInterfaceId;
            ThrowForShellHResult(
                FileOperationNativeMethods.CoCreateInstance(
                    ref classId,
                    IntPtr.Zero,
                    ClsContextInProcessServer,
                    ref interfaceId,
                    out IntPtr operationPointer),
                CancellationToken.None);

            fileOperation = new IFileOperationNative(operationPointer);
            ThrowForShellHResult(
                fileOperation.Advise(sink, out adviseCookie),
                CancellationToken.None);
            watchdog.Pulse();
            ThrowForShellHResult(
                fileOperation.SetOperationFlags(operationFlags),
                CancellationToken.None);
            ownerWindowHandle = SanitizeShellOwnerWindow(ownerWindowHandle);
            if (ownerWindowHandle != IntPtr.Zero)
            {
                ThrowForShellHResult(
                    fileOperation.SetOwnerWindow(ownerWindowHandle),
                    CancellationToken.None);
            }

            foreach (string path in existingPaths)
            {
                IntPtr item = CreateShellItem(path, CancellationToken.None);
                retainedShellItems.Add(item);
                ThrowForShellHResult(
                    fileOperation.DeleteItem(item, IntPtr.Zero),
                    CancellationToken.None);
                watchdog.Pulse();
            }

            if (managedFolder is not null)
            {
                // The STA queue and Shell item preparation can take time. Recheck
                // identity here, after the wait and before committing the batch.
                ValidateManagedFolder(managedFolder);
                InteractionBreadcrumbRecorder.Record("managed-close", "perform-recycle");
            }
            if (verifyBeforeRecycle is not null && !existingPaths.All(verifyBeforeRecycle))
                throw new OperationCanceledException();

            watchdog.Pulse();
            int performResult = fileOperation.PerformOperations();
            int abortedResult = fileOperation.GetAnyOperationsAborted(out bool aborted);
            if (abortedResult < 0 && performResult >= 0)
            {
                performResult = abortedResult;
            }

            return sink.BuildOutcome(aborted, performResult);
        }
        finally
        {
            if (fileOperation is not null && adviseCookie != 0)
            {
                try
                {
                    _ = fileOperation.Unadvise(adviseCookie);
                }
                catch
                {
                }
            }

            foreach (IntPtr shellItem in retainedShellItems)
            {
                Marshal.Release(shellItem);
            }

            fileOperation?.Dispose();
            GC.KeepAlive(sink);
            if (uninitialize)
            {
                FileOperationNativeMethods.CoUninitialize();
            }
        }
    }

    private static bool IsNonTransferCopyEngineResult(int hr) =>
        hr is CopyEngineNotHandledHResult or
              CopyEngineUserIgnoredHResult or
              CopyEnginePendingHResult;

    [GeneratedComClass]
    internal sealed partial class ShellDeleteProgressSink(
        IReadOnlyList<string> requestedPaths,
        bool interactive,
        bool allowUndo,
        StaOperationWatchdog watchdog, Func<string, bool>? verifyBeforeRecycle = null) : IFileOperationProgressSinkNative
    {
        private const int SuccessHResult = 0;
        private readonly HashSet<string> _deleted = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _recycled = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _recycleLocations = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _permanentlyDeleted = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _failed = new(StringComparer.OrdinalIgnoreCase);
        private bool _userCanceled;
        private bool _checkedBatch;

        private void Pulse()
        {
            watchdog.MarkOperationStarted();
            watchdog.Pulse();
        }

        internal ShellDeleteOutcome BuildOutcome(bool aborted, int performHResult)
        {
            bool canceled = _userCanceled ||
                performHResult == ErrorCancelledHResult ||
                performHResult == CopyEngineUserCancelledHResult ||
                (aborted && _failed.Count == 0);

            // A rename, an offline provider or access denial also makes a
            // path disappear. Only PostDeleteItem can confirm what happened.
            var failures = _failed
                .Select(kvp => new ShellDeleteItemFailure(kvp.Key, kvp.Value))
                .ToArray();
            return new ShellDeleteOutcome(
                _deleted,
                _recycled,
                _permanentlyDeleted,
                failures,
                canceled,
                performHResult) { RecycleLocations = _recycleLocations };
        }

        public int StartOperations()
        {
            Pulse();
            return SuccessHResult;
        }

        public int FinishOperations(int result)
        {
            Pulse();
            if (result == ErrorCancelledHResult || result == CopyEngineUserCancelledHResult)
            {
                _userCanceled = true;
            }

            return SuccessHResult;
        }

        public int PreRenameItem(uint flags, IntPtr item, IntPtr newName) { Pulse(); return SuccessHResult; }
        public int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int renameResult, IntPtr newlyCreatedItem) { Pulse(); return SuccessHResult; }
        public int PreMoveItem(uint flags, IntPtr item, IntPtr destinationFolder, IntPtr newName) { Pulse(); return SuccessHResult; }
        public int PostMoveItem(uint flags, IntPtr item, IntPtr destinationFolder, IntPtr newName, int moveResult, IntPtr newlyCreatedItem) { Pulse(); return SuccessHResult; }
        public int PreCopyItem(uint flags, IntPtr item, IntPtr destinationFolder, IntPtr newName) { Pulse(); return SuccessHResult; }
        public int PostCopyItem(uint flags, IntPtr item, IntPtr destinationFolder, IntPtr newName, int copyResult, IntPtr newlyCreatedItem) { Pulse(); return SuccessHResult; }

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            Pulse();
            if (verifyBeforeRecycle is not null)
            {
                try
                {
                    // A confirmation may have been displayed since the batch
                    // was queued. Check every original before the first item,
                    // then check each subsequent item at its own handoff.
                    if (!_checkedBatch)
                    {
                        if (!requestedPaths.All(verifyBeforeRecycle))
                            return ErrorCancelledHResult;
                        _checkedBatch = true;
                    }
                    if (NormalizeOptionalPath(TryGetShellItemPath(item)) is not { } candidate ||
                        !verifyBeforeRecycle(candidate))
                        return ErrorCancelledHResult;
                }
                catch (Exception)
                {
                    // No exception may escape a COM progress callback. Fail closed.
                    return ErrorCancelledHResult;
                }
            }
            if (!interactive &&
                allowUndo &&
                (flags & TransferSourceDeleteRecycleIfPossible) == 0)
            {
                // Never allow a headless recycle request to degrade silently
                // into permanent deletion (oversized file, USB/RAM/SUBST, or
                // disabled Recycle Bin).
                string? path = NormalizeOptionalPath(TryGetShellItemPath(item));
                if (!string.IsNullOrWhiteSpace(path))
                {
                    _failed[path] = CopyEngineRecycleBinNotFoundHResult;
                }

                return CopyEngineRecycleBinNotFoundHResult;
            }

            return SuccessHResult;
        }

        public int PostDeleteItem(
            uint flags,
            IntPtr item,
            int deleteResult,
            IntPtr newlyCreatedItem)
        {
            Pulse();
            if (IsNonTransferCopyEngineResult(deleteResult))
                return SuccessHResult;
            string? path = NormalizeOptionalPath(TryGetShellItemPath(item));
            if (deleteResult >= 0)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    _deleted.Add(path);
                    _failed.Remove(path);
                    if (newlyCreatedItem != IntPtr.Zero)
                    {
                        _recycled.Add(path);
                        if (NormalizeOptionalPath(TryGetShellItemPath(newlyCreatedItem)) is { } recycled)
                        {
                            _recycleLocations[path] = recycled;
                        }
                    }
                    else
                    {
                        _permanentlyDeleted.Add(path);
                    }
                }

                return SuccessHResult;
            }

            if (deleteResult == ErrorCancelledHResult ||
                deleteResult == CopyEngineUserCancelledHResult)
            {
                _userCanceled = true;
                return SuccessHResult;
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                _failed[path] = deleteResult;
            }

            return SuccessHResult;
        }

        public int PreNewItem(uint flags, IntPtr destinationFolder, IntPtr newName) { Pulse(); return SuccessHResult; }
        public int PostNewItem(uint flags, IntPtr destinationFolder, IntPtr newName, IntPtr templateName, uint fileAttributes, int newItemResult, IntPtr newItem) { Pulse(); return SuccessHResult; }
        public int UpdateProgress(uint totalWork, uint completedWork) { Pulse(); return SuccessHResult; }
        public int ResetTimer() { Pulse(); return SuccessHResult; }
        public int PauseTimer() { watchdog.PauseForUser(); return SuccessHResult; }
        public int ResumeTimer() { watchdog.ResumeAfterUser(); return SuccessHResult; }

        private static string? NormalizeOptionalPath(string? rawPath)
        {
            return string.IsNullOrWhiteSpace(rawPath)
                ? null
                : NormalizeExtendedPath(rawPath);
        }

        private static string NormalizeExtendedPath(string rawPath)
        {
            string candidate = rawPath;
            if (candidate.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                candidate = @"\\" + candidate[8..];
            }
            else if (candidate.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate[4..];
            }

            try
            {
                return Path.GetFullPath(candidate);
            }
            catch
            {
                return candidate;
            }
        }
    }

    [GeneratedComClass]
    internal sealed partial class ShellFileOperationProgressSink :
        IFileOperationProgressSinkNative
    {
        private const int SuccessHResult = 0;
        private readonly IReadOnlyList<TransferOperation> _operations;
        private readonly CancellationToken _cancellationToken;
        private readonly Action<FileTransferResult>? _itemCompleted;
        private readonly StaOperationWatchdog? _watchdog;
        private int _receiptError;
        private readonly bool _move;
        private readonly bool _hasSourceGuards;
        private readonly Dictionary<string, OperationSinkState> _states =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _skippedSourcePaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _completedDestinations = new(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlySet<string> SkippedSourcePaths => _skippedSourcePaths;

        private sealed class OperationSinkState(TransferOperation operation)
        {
            public TransferOperation Operation { get; } = operation;
            public string DestinationKey { get; } = NormalizeExtendedPath(operation.DestinationPath);
            public string? RealizedTopDestinationPath { get; set; }
            public bool TopCompletedCallbackSeen { get; set; }
            public HistoryStamp? WrittenStamp { get; set; }
            public bool HadOverwrite { get; set; }
            public bool HasSkippedItems { get; set; }
            public bool PreExistingScanIncomplete { get; set; }
            public HashSet<string> PreExistingDestinationFiles { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public List<FileTransferResult> NestedTransfers { get; } = [];
        }

        internal ShellFileOperationProgressSink(
            IReadOnlyList<TransferOperation> operations,
            CancellationToken cancellationToken,
            Action<FileTransferResult>? itemCompleted,
            bool move,
            StaOperationWatchdog? watchdog = null)
        {
            _move = move;
            _itemCompleted = itemCompleted;
            _operations = operations;
            _cancellationToken = cancellationToken;
            _watchdog = watchdog;
            foreach (TransferOperation operation in operations)
            {
                _hasSourceGuards |= operation.VerifyBeforeMove is not null || operation.OriginalSource.HasValue;
                // Shell callbacks normally return a DOS or UNC path even for
                // an extended-length source. Match the two representations
                // without changing the path used to revalidate the file ID.
                if (!_states.TryAdd(NormalizeExtendedPath(operation.SourcePath), new OperationSinkState(operation)))
                    throw new IOException("The same Shell source appears more than once in the transfer.");
            }
        }

        internal int FinishHResult { get; private set; }

        internal int FailedItemCount { get; private set; }

        internal int FirstFailedItemHResult { get; private set; }

        internal void CapturePreExistingDestinationState()
        {
            foreach (OperationSinkState state in _states.Values)
            {
                Pulse();
                string destPath = NormalizeExtendedPath(state.Operation.DestinationPath);
                if (!state.Operation.SourceIsDirectory)
                {
                    if (File.Exists(destPath))
                    {
                        state.PreExistingDestinationFiles.Add(destPath);
                    }

                    continue;
                }

                if (!Directory.Exists(destPath))
                {
                    continue;
                }

                var pending = new Stack<string>();
                pending.Push(destPath);
                while (pending.Count > 0)
                {
                    Pulse();
                    string current = pending.Pop();
                    try
                    {
                        foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                        {
                            if (state.PreExistingDestinationFiles.Count >= MaxShellPreExistingTargetFiles)
                            {
                                state.PreExistingScanIncomplete = true;
                                pending.Clear();
                                break;
                            }

                            string fullEntry = NormalizeExtendedPath(entry);
                            if (Directory.Exists(fullEntry))
                            {
                                if (!IsFileSystemLink(fullEntry))
                                {
                                    pending.Push(fullEntry);
                                }
                            }
                            else
                            {
                                state.PreExistingDestinationFiles.Add(fullEntry);
                            }
                        }
                    }
                    catch
                    {
                        state.PreExistingScanIncomplete = true;
                        break;
                    }
                }
            }
        }

        internal (IReadOnlyList<FileTransferResult> Results, bool HasIncompleteDirectoryOperation, int UnaccountedOperationCount)
            BuildCompletedResults()
        {
            var results = new List<FileTransferResult>(_operations.Count);
            bool hasIncompleteDirectory = false;
            int unaccounted = 0;
            foreach (TransferOperation operation in _operations)
            {
                if (!_states.TryGetValue(NormalizeExtendedPath(operation.SourcePath), out OperationSinkState? state))
                {
                    continue;
                }

                string topDest = state.RealizedTopDestinationPath ?? operation.DestinationPath;
                if (!operation.SourceIsDirectory)
                {
                    if (state.TopCompletedCallbackSeen &&
                        (!_move || IsCompletedShellMove(operation.SourcePath, topDest)))
                    {
                        results.Add(new FileTransferResult(operation.SourcePath, topDest)
                        {
                            WrittenStamp = state.WrittenStamp,
                            HadOverwrite = state.HadOverwrite
                        });
                    }
                    else if (!state.HasSkippedItems)
                    {
                        unaccounted++;
                    }

                    continue;
                }

                List<FileTransferResult> verifiedNested = VerifyNestedTransfers(state.NestedTransfers, _move);
                bool topCompleted = _move
                    ? IsCompletedShellMove(operation.SourcePath, topDest)
                    : (state.TopCompletedCallbackSeen || verifiedNested.Count > 0) &&
                      Directory.Exists(topDest);
                bool hadOverwrite = state.HadOverwrite ||
                    (state.PreExistingScanIncomplete && verifiedNested.Count > 0);

                if (topCompleted)
                {
                    results.Add(new FileTransferResult(operation.SourcePath, topDest)
                    {
                        WrittenStamp = state.WrittenStamp,
                        CopiedTree = !_move && !hadOverwrite && verifiedNested.Count == 0
                            ? FolderCopyReceipt.Capture(topDest) : null,
                        MergedLeafResults = verifiedNested.Count > 0 ? verifiedNested : null,
                        HadOverwrite = hadOverwrite
                    });
                }
                else if (_move && verifiedNested.Count > 0)
                {
                    hasIncompleteDirectory |= !state.HasSkippedItems;
                    foreach (FileTransferResult partialLeaf in PruneRedundantMovedDescendants(verifiedNested))
                    {
                        results.Add(partialLeaf with { HadOverwrite = hadOverwrite });
                    }
                }
                else if (!state.HasSkippedItems)
                {
                    unaccounted++;
                }
            }

            return (results, hasIncompleteDirectory, unaccounted);
        }

        private static List<FileTransferResult> VerifyNestedTransfers(
            IReadOnlyList<FileTransferResult> candidates,
            bool move)
        {
            if (candidates.Count == 0)
            {
                return [];
            }

            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var verified = new List<FileTransferResult>(candidates.Count);
            foreach (FileTransferResult candidate in candidates)
            {
                bool ok = move
                    ? IsCompletedShellMove(candidate.SourcePath, candidate.DestinationPath)
                    : (File.Exists(candidate.DestinationPath) || Directory.Exists(candidate.DestinationPath));
                if (ok && seenSources.Add(candidate.SourcePath))
                {
                    verified.Add(candidate);
                }
            }

            return verified;
        }

        private static IReadOnlyList<FileTransferResult> PruneRedundantMovedDescendants(
            IReadOnlyList<FileTransferResult> verifiedNested)
        {
            string[] movedDirectories = verifiedNested
                .Where(static r => Directory.Exists(r.DestinationPath))
                .Select(static r => r.SourcePath)
                .ToArray();
            if (movedDirectories.Length == 0)
            {
                return verifiedNested;
            }

            return verifiedNested
                .Where(candidate => !movedDirectories.Any(dirSource =>
                    IsStrictDescendantPath(candidate.SourcePath, dirSource)))
                .ToArray();
        }

        // Every Shell callback is observable progress: it renews the
        // watchdog so a legitimate minute-level transfer is never mistaken
        // for the wedged state of feedback 455.
        private void Pulse()
        {
            _watchdog?.MarkOperationStarted();
            _watchdog?.Pulse();
        }

        public int StartOperations()
        {
            Pulse();
            return CancellationResult();
        }

        public int FinishOperations(int result)
        {
            Pulse();
            FinishHResult = result;
            return SuccessHResult;
        }

        public int PreRenameItem(
            uint flags,
            IntPtr item,
            IntPtr newName)
        {
            Pulse();
            return CancellationResult();
        }

        public int PostRenameItem(
            uint flags,
            IntPtr item,
            IntPtr newName,
            int renameResult,
            IntPtr newlyCreatedItem)
        {
            Pulse();
            if (renameResult >= 0 && !IsNonTransferCopyEngineResult(renameResult))
            {
                MarkDestinationMutationIfApplicable(TryGetNormalizedItemPath(item));
            }

            return SuccessHResult;
        }

        public int PreMoveItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName)
            => ValidateTransferItem(item);

        private int ValidateTransferItem(IntPtr item)
        {
            Pulse();
            if (!_hasSourceGuards) return CancellationResult();
            try
            {
                // A conflict prompt can separate queuing from the actual copy.
                // The Shell also reports children of a selected folder, whose
                // timestamps can change while the merge is in progress.
                var state = FindOwningOperationState(TryGetNormalizedItemPath(item), null, out bool nested);
                if (state is null) return ErrorCancelledHResult;
                if (!nested)
                {
                    if (_move) state.Operation.ValidateReplay();
                    else state.Operation.ValidateSource(move: false);
                }
            }
            catch (Exception ex)
            {
                App.Log($"[ShellTransfer] Source revalidation failed: {ex.GetType().Name}");
                return ErrorCancelledHResult;
            }
            return CancellationResult();
        }

        public int PostMoveItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName,
            int moveResult,
            IntPtr newlyCreatedItem)
        {
            Pulse();
            RecordTransferResult(item, destinationFolder, newName, newlyCreatedItem, moveResult);
            return CancellationResult();
        }

        public int PreCopyItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName)
            => ValidateTransferItem(item);

        public int PostCopyItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName,
            int copyResult,
            IntPtr newlyCreatedItem)
        {
            Pulse();
            RecordTransferResult(item, destinationFolder, newName, newlyCreatedItem, copyResult);
            return CancellationResult();
        }

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            Pulse();
            return CancellationResult();
        }

        public int PostDeleteItem(
            uint flags,
            IntPtr item,
            int deleteResult,
            IntPtr newlyCreatedItem)
        {
            Pulse();
            if (deleteResult >= 0 && !IsNonTransferCopyEngineResult(deleteResult))
            {
                MarkDestinationMutationIfApplicable(TryGetNormalizedItemPath(item));
            }

            return SuccessHResult;
        }

        public int PreNewItem(
            uint flags,
            IntPtr destinationFolder,
            IntPtr newName)
        {
            Pulse();
            return CancellationResult();
        }

        public int PostNewItem(
            uint flags,
            IntPtr destinationFolder,
            IntPtr newName,
            IntPtr templateName,
            uint fileAttributes,
            int newItemResult,
            IntPtr newItem)
        {
            Pulse();
            return SuccessHResult;
        }

        public int UpdateProgress(uint totalWork, uint completedWork)
        {
            if (completedWork > 0) _watchdog?.WindowScope?.Progress();
            Pulse();
            return CancellationResult();
        }

        public int ResetTimer()
        {
            Pulse();
            return SuccessHResult;
        }

        public int PauseTimer()
        {
            _watchdog?.PauseForUser();
            _watchdog?.WindowScope?.Waiting(true);
            return SuccessHResult;
        }

        public int ResumeTimer()
        {
            _watchdog?.ResumeAfterUser();
            _watchdog?.WindowScope?.Waiting(false);
            return SuccessHResult;
        }

        private int CancellationResult()
        {
            return _receiptError != 0 ? _receiptError : _cancellationToken.IsCancellationRequested
                ? ErrorCancelledHResult
                : SuccessHResult;
        }

        private static string? TryGetNormalizedItemPath(IntPtr item)
        {
            string? raw = TryGetShellItemPath(item);
            return string.IsNullOrWhiteSpace(raw) ? null : NormalizeExtendedPath(raw);
        }

        private static string NormalizeExtendedPath(string rawPath)
        {
            string candidate = rawPath;
            if (candidate.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                candidate = @"\\" + candidate[8..];
            }
            else if (candidate.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) &&
                     candidate.Length >= 7 && char.IsAsciiLetter(candidate[4]) &&
                     candidate[5] == ':' && candidate[6] == '\\')
            {
                candidate = candidate[4..];
            }

            try
            {
                return Path.GetFullPath(candidate);
            }
            catch
            {
                return candidate;
            }
        }

        private static string? ResolveCallbackDestinationPath(
            string? sourcePath,
            IntPtr destinationFolder,
            IntPtr newName,
            IntPtr newlyCreatedItem)
        {
            string? createdPath = TryGetNormalizedItemPath(newlyCreatedItem);
            if (!string.IsNullOrWhiteSpace(createdPath))
            {
                return createdPath;
            }

            string? folderPath = TryGetNormalizedItemPath(destinationFolder);
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            string? explicitName = newName != IntPtr.Zero
                ? Marshal.PtrToStringUni(newName)
                : null;
            string? leafName = !string.IsNullOrWhiteSpace(explicitName)
                ? explicitName
                : (!string.IsNullOrWhiteSpace(sourcePath)
                    ? Path.GetFileName(Path.TrimEndingDirectorySeparator(sourcePath))
                    : null);
            if (string.IsNullOrWhiteSpace(leafName))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(Path.Combine(folderPath, leafName));
            }
            catch
            {
                return null;
            }
        }

        private OperationSinkState? FindOwningOperationState(
            string? sourcePath,
            string? destinationPath,
            out bool isNestedItem)
        {
            isNestedItem = false;
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                if (_states.TryGetValue(sourcePath, out OperationSinkState? exactState))
                {
                    return exactState;
                }

                foreach (var (root, nestedState) in _states)
                {
                    if (nestedState.Operation.SourceIsDirectory && IsStrictDescendantPath(sourcePath, root))
                    {
                        isNestedItem = true;
                        return nestedState;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(destinationPath))
            {
                foreach (OperationSinkState destMatch in _states.Values)
                {
                    if (string.Equals(destMatch.DestinationKey, destinationPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return destMatch;
                    }
                }
            }

            return null;
        }

        private void MarkDestinationMutationIfApplicable(string? mutatedPath)
        {
            if (string.IsNullOrWhiteSpace(mutatedPath))
            {
                return;
            }

            foreach (OperationSinkState state in _states.Values)
            {
                string destRoot = NormalizeExtendedPath(state.Operation.DestinationPath);
                if (string.Equals(mutatedPath, destRoot, StringComparison.OrdinalIgnoreCase) ||
                    (state.Operation.SourceIsDirectory && IsStrictDescendantPath(mutatedPath, destRoot)))
                {
                    if (state.PreExistingDestinationFiles.Contains(mutatedPath) ||
                        state.PreExistingScanIncomplete)
                    {
                        state.HadOverwrite = true;
                    }
                }
            }
        }

        private void RecordTransferResult(
            IntPtr sourceItem,
            IntPtr destinationFolder,
            IntPtr newName,
            IntPtr newlyCreatedItem,
            int operationResult)
        {
            string? sourcePath = TryGetNormalizedItemPath(sourceItem);
            string? resolvedDestinationPath = ResolveCallbackDestinationPath(
                sourcePath, destinationFolder, newName, newlyCreatedItem);
            RecordTransferResult(sourcePath, resolvedDestinationPath, operationResult);
        }

        internal void RecordTransferResult(string? sourcePath, string? resolvedDestinationPath, int operationResult)
        {
            OperationSinkState? state = FindOwningOperationState(
                sourcePath, resolvedDestinationPath, out bool isNestedItem);
            if (operationResult == CopyEngineUserIgnoredHResult && state is not null && sourcePath is not null)
            {
                state.HasSkippedItems = true;
                if (!_skippedSourcePaths.Any(parent => IsStrictDescendantPath(sourcePath, parent)))
                {
                    _skippedSourcePaths.RemoveWhere(child => IsStrictDescendantPath(child, sourcePath));
                    _skippedSourcePaths.Add(sourcePath);
                }
                return;
            }
            if (operationResult < 0)
            {
                if (operationResult != ErrorCancelledHResult &&
                    operationResult != CopyEngineUserCancelledHResult)
                {
                    FailedItemCount++;
                    if (FirstFailedItemHResult == 0)
                    {
                        FirstFailedItemHResult = operationResult;
                    }
                }

                return;
            }

            if (IsNonTransferCopyEngineResult(operationResult))
            {
                return;
            }

            if (state is null)
            {
                return;
            }

            if (resolvedDestinationPath is null &&
                !isNestedItem &&
                Directory.Exists(state.Operation.DestinationPath))
            {
                resolvedDestinationPath = NormalizeExtendedPath(state.Operation.DestinationPath);
            }

            if (string.IsNullOrWhiteSpace(resolvedDestinationPath))
            {
                return;
            }

            // If a non-directory item landed on a destination path that already
            // existed as a file before PerformOperations started, the destination
            // file was overwritten ("Replace" in the Shell conflict dialog).
            if (!Directory.Exists(resolvedDestinationPath) &&
                (state.PreExistingDestinationFiles.Contains(resolvedDestinationPath) ||
                 _completedDestinations.Contains(resolvedDestinationPath)))
            {
                state.HadOverwrite = true;
            }
            _completedDestinations.Add(resolvedDestinationPath);

            if (isNestedItem)
            {
                if (!string.IsNullOrWhiteSpace(sourcePath) &&
                    (File.Exists(resolvedDestinationPath) || Directory.Exists(resolvedDestinationPath)))
                {
                    state.NestedTransfers.Add(new FileTransferResult(
                        sourcePath,
                        resolvedDestinationPath));
                }

                return;
            }

            state.RealizedTopDestinationPath = resolvedDestinationPath;
            if (!_move && !state.HadOverwrite)
                state.WrittenStamp = ReadHistoryStamp(resolvedDestinationPath);
            state.TopCompletedCallbackSeen = true;
            if (_move && !IsCompletedShellMove(state.Operation.SourcePath, resolvedDestinationPath))
            {
                return;
            }

            var topResult = new FileTransferResult(
                state.Operation.SourcePath,
                resolvedDestinationPath)
            {
                HadOverwrite = state.HadOverwrite
            };
            try
            {
                _itemCompleted?.Invoke(topResult);
            }
            catch (Exception ex)
            {
                // Never let a managed exception escape a COM callback. Stop
                // before another item if the durable receipt cannot be saved.
                _receiptError = ex.HResult < 0 ? ex.HResult : unchecked((int)0x80004005);
                FailedItemCount++;
                FirstFailedItemHResult = _receiptError;
            }
        }
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
    [Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IFileOperationProgressSinkNative
    {
        [PreserveSig]
        int StartOperations();

        [PreserveSig]
        int FinishOperations(int result);

        [PreserveSig]
        int PreRenameItem(
            uint flags,
            IntPtr item,
            IntPtr newName);

        [PreserveSig]
        int PostRenameItem(
            uint flags,
            IntPtr item,
            IntPtr newName,
            int renameResult,
            IntPtr newlyCreatedItem);

        [PreserveSig]
        int PreMoveItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName);

        [PreserveSig]
        int PostMoveItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName,
            int moveResult,
            IntPtr newlyCreatedItem);

        [PreserveSig]
        int PreCopyItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName);

        [PreserveSig]
        int PostCopyItem(
            uint flags,
            IntPtr item,
            IntPtr destinationFolder,
            IntPtr newName,
            int copyResult,
            IntPtr newlyCreatedItem);

        [PreserveSig]
        int PreDeleteItem(uint flags, IntPtr item);

        [PreserveSig]
        int PostDeleteItem(
            uint flags,
            IntPtr item,
            int deleteResult,
            IntPtr newlyCreatedItem);

        [PreserveSig]
        int PreNewItem(
            uint flags,
            IntPtr destinationFolder,
            IntPtr newName);

        [PreserveSig]
        int PostNewItem(
            uint flags,
            IntPtr destinationFolder,
            IntPtr newName,
            IntPtr templateName,
            uint fileAttributes,
            int newItemResult,
            IntPtr newItem);

        [PreserveSig]
        int UpdateProgress(uint totalWork, uint completedWork);

        [PreserveSig]
        int ResetTimer();

        [PreserveSig]
        int PauseTimer();

        [PreserveSig]
        int ResumeTimer();
    }

    // A small owned native wrapper avoids RCWs and works in Native AOT too.
    private sealed unsafe class IFileOperationNative(IntPtr pointer) : IDisposable
    {
        private IntPtr _sinkPointer;
        private void** Table => *(void***)pointer;
        public int Advise(IFileOperationProgressSinkNative sink, out uint cookie)
        {
            _sinkPointer = (IntPtr)ComInterfaceMarshaller<IFileOperationProgressSinkNative>.ConvertToUnmanaged(sink);
            fixed (uint* value = &cookie)
                return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int>)Table[3])(pointer, _sinkPointer, value);
        }
        public int Unadvise(uint cookie) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Table[4])(pointer, cookie);
        public int SetOperationFlags(uint flags) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Table[5])(pointer, flags);
        public int SetOwnerWindow(IntPtr owner) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Table[9])(pointer, owner);
        public int MoveItem(IntPtr source, IntPtr folder, string name, IntPtr sink) => Queue(14, source, folder, name, sink);
        public int CopyItem(IntPtr source, IntPtr folder, string name, IntPtr sink) => Queue(16, source, folder, name, sink);
        public int DeleteItem(IntPtr item, IntPtr sink) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Table[18])(pointer, item, sink);
        private int Queue(int slot, IntPtr source, IntPtr folder, string name, IntPtr sink)
        {
            fixed (char* text = name)
                return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, char*, IntPtr, int>)Table[slot])(pointer, source, folder, text, sink);
        }
        public int PerformOperations() => ((delegate* unmanaged[Stdcall]<IntPtr, int>)Table[21])(pointer);
        public int GetAnyOperationsAborted(out bool aborted)
        {
            int value = 0;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Table[22])(pointer, &value);
            aborted = value != 0;
            return hr;
        }
        public static int GetDisplayName(IntPtr item, uint kind, out IntPtr name)
        {
            fixed (IntPtr* value = &name)
                return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)item)[5])(item, kind, value);
        }
        public void Dispose()
        {
            Marshal.Release(pointer);
            if (_sinkPointer != IntPtr.Zero)
                ComInterfaceMarshaller<IFileOperationProgressSinkNative>.Free((void*)_sinkPointer);
        }
    }

    // ole32/shell32 COM entry points live in
    // DeskBox.Platform.FileOperationNativeMethods.
}

using DeskBox.Models;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Services;

public sealed partial class DesktopOrganizationTransaction
{
    internal static SemaphoreSlim OperationGate { get; } = new(1, 1);

    private readonly SettingsService _settingsService;
    private readonly FileService _fileService;
    private readonly DesktopOrganizationRecoveryStore _recoveryStore;
    private readonly IDesktopOrganizationTransfer _transfer;
    private readonly WidgetManager? _widgetManager;

    // Automatic runs recheck consent, the rule and the file identity after
    // acquiring the shared gate and immediately before handing off a move.
    internal Func<bool>? IsAutomaticMoveCurrent { get; init; }

    public bool HasPendingRecovery => _recoveryStore.HasPendingJournal;

    internal DesktopAutoOrganizationSuppressionRegistry? AutoOrganizationSuppressions { get; init; }

    internal DesktopIconPositionService? DesktopIconPositions { get; init; }

    public DesktopOrganizationTransaction(
        SettingsService settingsService,
        FileService fileService,
        DesktopOrganizationRecoveryStore? recoveryStore = null,
        IDesktopOrganizationTransfer? transfer = null,
        WidgetManager? widgetManager = null)
    {
        _settingsService = settingsService;
        _fileService = fileService;
        _transfer = transfer ?? new DesktopOrganizationTransfer(fileService);
        _recoveryStore = recoveryStore ?? new DesktopOrganizationRecoveryStore();
        _widgetManager = widgetManager;
    }

    public async Task<DesktopOrganizationExecutionResult> ExecuteAsync(
        DesktopOrganizationPlan plan,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(plan, progress: null, cancellationToken);
    }

    public async Task<DesktopOrganizationExecutionResult> ExecuteAsync(
        DesktopOrganizationPlan plan,
        IProgress<DesktopOrganizationProgress>? progress,
        CancellationToken cancellationToken = default,
        IntPtr ownerWindowHandle = default)
    {
        await OperationGate.WaitAsync(cancellationToken);
        try
        {
            _settingsService.RequireWritableProfile();
            if (HasPendingRecovery)
                throw new DesktopOrganizationPendingRecoveryException();
            if (IsAutomaticMoveCurrent?.Invoke() == false)
                throw new OperationCanceledException();
            ValidatePlan(plan);
            ValidateAvailableSpace(plan);

            var settings = _settingsService.Settings;
            var historyEntries = _settingsService.OrganizationHistory.Entries;
            var originalWidgets = settings.Widgets.ToList();
            var originalRules = settings.DesktopOrganizationRules.ToList();
            var originalHistory = historyEntries.ToList();
            var createdDirectories = new List<string>();
            var retainedItems = new List<DesktopOrganizationRetainedItem>();
            var createdWidgets = CreateCandidateWidgets(plan, settings);
            var journal = BuildJournal(plan);
            // Flips exactly once the durable commit lands and the journal is
            // cleared; past that point the catch below must never roll the
            // in-memory settings back — the physical moves are committed and
            // no journal remains to reconcile them.
            bool committed = false;
            DesktopIconCaptureSnapshot desktopIconCapture = DesktopIconCaptureSnapshot.Empty;

            try
            {
                foreach (DesktopOrganizationTargetPlan target in plan.Targets)
                {
                    try
                    {
                        if (!Directory.Exists(target.TargetDirectoryPath))
                        {
                            if (IsAutomaticMoveCurrent is not null)
                                throw new OrganizerService.MappedFolderUnavailableException(target.TargetDirectoryPath);
                            Directory.CreateDirectory(target.TargetDirectoryPath);
                            createdDirectories.Add(target.TargetDirectoryPath);
                            (journal.CreatedDirectories ??= []).Add(target.TargetDirectoryPath);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        retainedItems.AddRange(target.Items.Select(item =>
                            CreateRetainedItem(item, ex)));
                        journal.Items.RemoveAll(item => string.Equals(
                            item.TargetWidgetId,
                            target.TargetWidgetId,
                            StringComparison.Ordinal));
                        App.Log(
                            $"[DesktopOrganization] Target unavailable " +
                            $"widget={target.TargetWidgetId} path={target.TargetDirectoryPath}: {ex}");
                    }
                }

                ReserveDestinations(journal);
                desktopIconCapture = DesktopIconPositions is not null && journal.Items.Count > 0
                    ? await DesktopIconPositions.CaptureBeforeMoveFromDesktopAsync(
                        journal.Items
                            .Select(item => new FileService.FileTransferPlan(item.SourcePath, item.DestinationPath))
                            .ToList(),
                        cancellationToken)
                    : DesktopIconCaptureSnapshot.Empty;
                if (journal.Items.Count > 0)
                {
                    await _recoveryStore.SaveAsync(journal);
                }
                int totalCount = journal.Items.Count;
                int completedCount = 0;
                var snapshotsByPath = plan.Targets
                    .SelectMany(target => target.Items)
                    .ToDictionary(
                        item => item.SourcePath,
                        StringComparer.OrdinalIgnoreCase);

                void ReportPersonalItemProgress(DesktopOrganizationRecoveryItem item)
                {
                    completedCount++;
                    progress?.Report(new DesktopOrganizationProgress(
                        completedCount,
                        totalCount,
                        item.TargetWidgetId,
                        plan.Targets.First(target => target.TargetWidgetId == item.TargetWidgetId).SuggestedDisplayName,
                        item.SourceScope));
                }

                void RecordCompleted(FileService.FileTransferResult result)
                {
                    var item = journal.Items.FirstOrDefault(candidate => string.Equals(
                        candidate.SourcePath, result.SourcePath, StringComparison.OrdinalIgnoreCase));
                    if (item is null || item.Completed) return;
                    // A cross-volume copy whose source cleanup failed is not a
                    // completed move, even if the transfer retained a full copy.
                    if (!FileService.IsCompletedShellMove(result.SourcePath, result.DestinationPath)) return;
                    item.DestinationPath = result.DestinationPath;
                    item.Completed = true;
                    RecordDestinationIdentity(item);
                    _recoveryStore.Save(journal);
                    if (item.SourceScope == DesktopOrganizationSourceScope.Personal)
                    {
                        ReportPersonalItemProgress(item);
                    }
                }

                // Personal files are grouped per target widget so N desktop files
                // share one transfer session and one SHChangeNotify refresh per
                // directory while still persisting per-item journal receipts.
                var batches = journal.Items
                    .Where(item => item.SourceScope == DesktopOrganizationSourceScope.Personal)
                    .GroupBy(item => item.TargetWidgetId, StringComparer.Ordinal)
                    .Select(group => group.ToList())
                    .ToList();
                var publicItems = journal.Items.Where(item => item.SourceScope == DesktopOrganizationSourceScope.Public).ToList();
                if (publicItems.Count > 0) batches.Add(publicItems);
                foreach (var batch in batches)
                {
                    bool isPublicBatch = batch[0].SourceScope == DesktopOrganizationSourceScope.Public;
                    var ready = new List<DesktopOrganizationRecoveryItem>();
                    foreach (var item in batch)
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (IsAutomaticMoveCurrent?.Invoke() == false)
                                throw new OperationCanceledException();
                            RevalidateSource(snapshotsByPath[item.SourcePath]);
                            ready.Add(item);
                        }
                        catch (Exception ex)
                        {
                            retainedItems.Add(CreateRetainedItem(snapshotsByPath[item.SourcePath], ex));
                            if (!isPublicBatch)
                            {
                                ReportPersonalItemProgress(item);
                            }
                        }
                    }
                    Exception? failure = null;
                    if (ready.Count > 0)
                    {
                        if (isPublicBatch)
                            progress?.Report(new DesktopOrganizationProgress(completedCount, totalCount,
                                ready[0].TargetWidgetId, string.Empty, DesktopOrganizationSourceScope.Public));
                        try
                        {
                            var results = await _transfer.MoveAsync(
                                ready.Select(item => new FileService.FileTransferPlan(item.SourcePath, item.DestinationPath)
                                {
                                    VerifyBeforeMove = () =>
                                    {
                                        RevalidateSource(snapshotsByPath[item.SourcePath]);
                                        return IsAutomaticMoveCurrent?.Invoke() != false;
                                    }
                                }).ToList(),
                                isPublicBatch,
                                ownerWindowHandle, RecordCompleted, cancellationToken);
                            foreach (var result in results) RecordCompleted(result);
                        }
                        catch (Exception ex)
                        {
                            if (ex is FileService.IFileTransferWithCompletedResults partial)
                                foreach (var result in partial.CompletedResults) RecordCompleted(result);
                            failure = ex;
                        }
                        foreach (var item in ready.Where(item => !item.Completed))
                        {
                            Exception itemError =
                                (_transfer as DesktopOrganizationTransfer)?.TryGetLastItemError(item.SourcePath) ??
                                failure ??
                                new IOException("The file was not moved.");
                            retainedItems.Add(CreateRetainedItem(snapshotsByPath[item.SourcePath], itemError));
                            if (!isPublicBatch)
                            {
                                ReportPersonalItemProgress(item);
                            }
                        }
                    }
                    if (isPublicBatch)
                    {
                        completedCount += batch.Count;
                        var last = batch[^1];
                        progress?.Report(new DesktopOrganizationProgress(completedCount, totalCount,
                            last.TargetWidgetId, plan.Targets.First(target => target.TargetWidgetId == last.TargetWidgetId).SuggestedDisplayName,
                            last.SourceScope));
                    }
                }

                if (DesktopIconPositions is not null)
                {
                    List<FileService.FileTransferResult> movedForPositions = journal.Items
                        .Where(static item => item.Completed)
                        .Select(static item => new FileService.FileTransferResult(
                            item.SourcePath,
                            item.DestinationPath))
                        .ToList();
                    if (movedForPositions.Count > 0)
                    {
                        await DesktopIconPositions.CommitAfterMoveOffDesktopAsync(
                            desktopIconCapture,
                            movedForPositions);
                    }
                }

                await RebaseCompletedShortcutsAndSaveJournalAsync(
                    journal,
                    isRestore: false);

                DesktopOrganizationPlan committedPlan = CreateCommittedPlan(
                    plan,
                    journal);
                var committedTargetIds = committedPlan.Targets
                    .Select(target => target.TargetWidgetId)
                    .ToHashSet(StringComparer.Ordinal);
                createdWidgets.RemoveAll(widget => !committedTargetIds.Contains(widget.Id));
                settings.Widgets.RemoveAll(widget =>
                    plan.Targets.Any(target =>
                        target.CreatesWidget &&
                        string.Equals(target.TargetWidgetId, widget.Id, StringComparison.Ordinal)) &&
                    !committedTargetIds.Contains(widget.Id));

                AddRulesForNewTargets(
                    committedPlan,
                    settings.DesktopOrganizationRules,
                    settings.WidgetLayout.Widgets,
                    settings.WidgetLayout.DeletedWidgetIds);
                OrganizationHistoryEntry history = CreateHistory(
                    committedPlan,
                    journal,
                    createdDirectories);
                if (history.Items.Count > 0)
                {
                    var previous = historyEntries.FirstOrDefault(entry => entry.Id == history.Id);
                    if (previous is not null)
                    {
                        OrganizationHistoryPolicy.MergeRetryHistory(history, previous);
                        foreach (var target in previous.Targets)
                        {
                            var mergedTarget = history.Targets.FirstOrDefault(candidate => candidate.WidgetId == target.WidgetId);
                            bool combinedDirCreated = target.DirectoryWasCreated || (mergedTarget?.DirectoryWasCreated == true);
                            history.Targets.RemoveAll(candidate => candidate.WidgetId == target.WidgetId);
                            target.DirectoryWasCreated = combinedDirCreated;
                            history.Targets.Add(target);
                        }
                        historyEntries.Remove(previous);
                    }
                    historyEntries.Insert(0, history);
                    // The entry cap is enforced by the retention policy in
                    // the compaction below (single source), which also knows
                    // about active undos and journal-protected entries.
                }

                if (history.Items.Count == 0)
                    history = historyEntries.FirstOrDefault(entry => entry.Id == plan.Id) ?? history;

                // The result page renders this run's completed receipts; the
                // persisted entry may be compacted to a summary right after
                // the journal is cleared below.
                var completedItems = history.Items.ToList();

                // Saving is the commit point: full receipts must be on disk
                // while the recovery journal still exists. Compacting before
                // this save would let a crash between save and journal clear
                // make RecoverPendingAsync treat committed moves as pending
                // and restore them back to the desktop. Settings land FIRST —
                // widget/rule state is the dependent half; the history receipt
                // drops LAST as the linearization point, so a durable receipt
                // proves both halves committed. A crash with settings durable
                // but no receipt leaves the journal effective: startup
                // recovery restores the files and RemoveUncommittedWidgets
                // reverts the settings half — a coherent rollback, never
                // moved files orphaned without their widget. SaveChecked is
                // load-bearing on both halves: a silent save failure would
                // clear the journal with no durable commit anywhere.
                if (!await _settingsService.SaveCheckedAsync(notifySubscribers: false) ||
                    !await _settingsService.OrganizationHistory.SaveCheckedAsync())
                {
                    throw new IOException(
                        "Persisting the desktop organization commit failed; the recovery journal is kept for the next launch.");
                }

                _recoveryStore.Clear();
                committed = true;

                // Post-commit maintenance: compaction and directory cleanup
                // are best effort. A failure here must surface to the caller
                // but never rolls back — the transaction is durable and the
                // journal is gone; at worst a larger settings file survives
                // for the next compaction pass.
                if (OrganizationHistoryPolicy.ApplyRetentionPolicy(historyEntries))
                {
                    await _settingsService.OrganizationHistory.SaveCheckedAsync();
                    await _settingsService.SaveAsync(notifySubscribers: false);
                }

                RemoveEmptyCreatedDirectories(createdDirectories);

                return new DesktopOrganizationExecutionResult
                {
                    History = history,
                    CompletedItems = completedItems,
                    CreatedWidgets = createdWidgets,
                    RetainedItems = retainedItems
                };
            }
            catch
            {
                if (committed)
                {
                    // The durable commit (settings save + journal clear) is
                    // done. Restoring the original in-memory graphs here
                    // would desynchronize settings from the already-moved
                    // files with no journal left to reconcile them.
                    throw;
                }

                if (DesktopIconPositions is not null && !desktopIconCapture.IsEmpty)
                {
                    List<FileService.FileTransferResult> partialMovedForPositions = journal.Items
                        .Where(static item => item.Completed)
                        .Select(static item => new FileService.FileTransferResult(
                            item.SourcePath,
                            item.DestinationPath))
                        .ToList();
                    if (partialMovedForPositions.Count > 0)
                    {
                        await DesktopIconPositions.CommitAfterMoveOffDesktopAsync(
                            desktopIconCapture,
                            partialMovedForPositions);
                    }
                }

                settings.Widgets = originalWidgets;
                settings.DesktopOrganizationRules = originalRules;
                _settingsService.OrganizationHistory.Entries = originalHistory;
                // Completed physical moves are never reversed here. The
                // journal keeps every recorded receipt, so the next launch's
                // RecoverPendingAsync — the same path that handles a crash —
                // restores what still matches its snapshot. An immediate
                // reverse move would relocate whatever happens to sit at the
                // destination now, with no content verification at all.
                RemoveEmptyCreatedDirectories(createdDirectories);
                // Checked-and-ignored: a receipt save failure inside the
                // rollback path must not replace the original exception. The
                // history rewrite lands FIRST on purpose: it removes any
                // durable receipt before the settings revert — a crash here
                // must never leave commit evidence without matching settings.
                await _settingsService.OrganizationHistory.SaveCheckedAsync();
                await _settingsService.SaveAsync(notifySubscribers: false);
                throw;
            }
        }
        finally
        {
            OperationGate.Release();
        }
    }

    private static void ValidatePlan(DesktopOrganizationPlan plan)
    {
        if (plan.Targets.Count == 0 || plan.EligibleItemCount == 0)
        {
            throw new InvalidOperationException("The desktop organization plan is empty.");
        }

        string desktop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.DesktopPath));
        string storage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.StorageRootPath));
        string? storageRoot = Path.GetPathRoot(storage);
        if (!string.IsNullOrWhiteSpace(storageRoot) &&
            string.Equals(
                storage,
                Path.TrimEndingDirectorySeparator(storageRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new DesktopOrganizationInvalidStorageRootException(
                "A drive root cannot be used as the managed storage folder.");
        }

        if (string.Equals(desktop, storage, StringComparison.OrdinalIgnoreCase) ||
            storage.StartsWith($"{desktop}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            throw new DesktopOrganizationInvalidStorageRootException(
                "The managed storage root cannot be the desktop or one of its subfolders.");
        }

        if (!string.IsNullOrWhiteSpace(plan.PublicDesktopPath) && FileService.PathsOverlap(storage, plan.PublicDesktopPath))
            throw new DesktopOrganizationInvalidStorageRootException("Managed storage overlaps the public desktop.");
        foreach (var item in plan.Targets.SelectMany(target => target.Items))
        {
            string root = item.SourceScope == DesktopOrganizationSourceScope.Public ? plan.PublicDesktopPath : plan.DesktopPath;
            if (string.IsNullOrWhiteSpace(root) || !item.IsEligible ||
                (item.SourceScope == DesktopOrganizationSourceScope.Public && !plan.IncludePublicDesktop) ||
                (item.SourceScope == DesktopOrganizationSourceScope.Personal && !plan.IncludePersonalDesktop) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(item.SourcePath)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("An item is outside the selected desktop scope.");
        }

        foreach (DesktopOrganizationTargetPlan target in plan.Targets)
        {
            string directory = Path.GetFullPath(target.TargetDirectoryPath);
            if (FileService.PathsOverlap(directory, desktop) ||
                (!string.IsNullOrWhiteSpace(plan.PublicDesktopPath) && FileService.PathsOverlap(directory, plan.PublicDesktopPath)))
            {
                throw new InvalidOperationException(
                    "An organization target cannot be the desktop or one of its subfolders.");
            }
            if (!directory.StartsWith(
                    $"{storage}{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(directory, storage, StringComparison.OrdinalIgnoreCase))
            {
                // Reused mapped widgets may intentionally live outside the
                // default root. Only new widget destinations are constrained.
                if (target.CreatesWidget)
                {
                    throw new InvalidOperationException("A new organization target is outside the managed storage root.");
                }
            }
        }
    }

    internal const long FreeSpaceSafetyMarginBytes = 16L * 1024 * 1024;

    internal static void ValidateAvailableSpace(
        DesktopOrganizationPlan plan,
        Func<string, long>? availableFreeBytesProvider = null)
    {
        foreach (var requirement in ComputeRequiredSpaceByDrive(plan))
        {
            long availableFreeBytes = availableFreeBytesProvider is not null
                ? availableFreeBytesProvider(requirement.Key)
                : QueryAvailableFreeBytes(requirement.Key);
            if (availableFreeBytes < requirement.Value + FreeSpaceSafetyMarginBytes)
            {
                throw new DesktopOrganizationInsufficientSpaceException(requirement.Key);
            }
        }
    }

    private static long QueryAvailableFreeBytes(string volumeRoot)
    {
        if (OperatingSystem.IsWindows() &&
            Platform.Kernel32NativeMethods.GetDiskFreeSpaceEx(
                volumeRoot,
                out ulong freeBytesAvailable,
                out _,
                out _))
        {
            return freeBytesAvailable > long.MaxValue
                ? long.MaxValue
                : (long)freeBytesAvailable;
        }

        string driveRoot = Path.GetPathRoot(volumeRoot) ?? volumeRoot;
        return new DriveInfo(driveRoot).AvailableFreeSpace;
    }

    /// <summary>
    /// A same-volume move is a metadata rename and consumes no additional
    /// space; only items crossing volumes (including mounted volume folders on
    /// the same drive letter) are charged against the target volume.
    /// </summary>
    internal static IReadOnlyDictionary<string, long> ComputeRequiredSpaceByDrive(
        DesktopOrganizationPlan plan)
    {
        var requiredByDrive = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in plan.Targets
                     .SelectMany(target => target.Items.Select(item => new
                     {
                         Target = target.TargetDirectoryPath,
                         Snapshot = item
                     })))
        {
            string? targetRoot = NormalizeVolumeRoot(
                FileService.GetComparableVolumeRoot(entry.Target, useParentPath: false));
            if (string.IsNullOrWhiteSpace(targetRoot) ||
                targetRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                continue;
            }

            string? targetIdentity = NormalizeVolumeRoot(
                FileService.GetComparableVolumeIdentity(entry.Target, useParentPath: false));
            string? sourceIdentity = NormalizeVolumeRoot(
                FileService.GetComparableVolumeIdentity(entry.Snapshot.SourcePath, useParentPath: false));
            if (string.Equals(targetIdentity, sourceIdentity, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            requiredByDrive.TryGetValue(targetRoot, out long current);
            requiredByDrive[targetRoot] = current + entry.Snapshot.Size;
        }

        return requiredByDrive;
    }

    private static string? NormalizeVolumeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        return Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;
    }

    internal static void RevalidateSource(
        DesktopOrganizationFileSnapshot item,
        Func<string, bool>? safeTraversableProbe = null,
        Func<string, FileAttributes>? attributesProbe = null)
    {
        var attributes = (attributesProbe ?? File.GetAttributes)(item.SourcePath);
        bool isSafeTraversable = (safeTraversableProbe ?? Platform.StorageMigrationNativeMethods.IsSafeTraversablePath)(item.SourcePath);
        if (((attributes & FileAttributes.Directory) != 0) != item.IsDirectory ||
            (item.SourceIdentity is { } expected && DesktopOrganizationScanner.ReadIdentity(item.SourcePath) != expected) ||
            (attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary)) != 0 || !isSafeTraversable)
            throw new DesktopOrganizationSourceChangedException(item.Name);
        if (item.IsDirectory)
        {
            var directory = new DirectoryInfo(item.SourcePath);
            if (!directory.Exists ||
                directory.LastWriteTimeUtc != item.LastWriteTimeUtc)
            {
                throw new DesktopOrganizationSourceChangedException(item.Name);
            }

            return;
        }

        var file = new FileInfo(item.SourcePath);
        if (!file.Exists ||
            file.Length != item.Size ||
            file.LastWriteTimeUtc != item.LastWriteTimeUtc)
        {
            throw new DesktopOrganizationSourceChangedException(item.Name);
        }
    }

    private List<WidgetConfig> CreateCandidateWidgets(
        DesktopOrganizationPlan plan,
        AppSettings settings)
    {
        var created = new List<WidgetConfig>();
        foreach (DesktopOrganizationTargetPlan target in plan.Targets.Where(target => target.CreatesWidget))
        {
            string managedFolderName = Path.GetRelativePath(plan.StorageRootPath, target.TargetDirectoryPath);
            var bounds = target.PlannedBounds;
            var config = new WidgetConfig
            {
                Id = target.TargetWidgetId,
                Name = target.SuggestedDisplayName,
                IsDefaultTitle = false,
                WidgetKind = WidgetKind.File,
                MappedFolderPath = target.TargetDirectoryPath,
                FollowsDefaultStoragePath = true,
                ManagedFolderName = managedFolderName,
                BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
                Width = settings.DefaultWidgetWidth,
                Height = settings.DefaultWidgetHeight,
                IsVisible = true
            };
            // Organizer-planned rects flow through the placement funnel as
            // explicit bounds (spec 5.8 step 1); without a manager (older
            // callers) the planned rect is applied directly as before.
            if (_widgetManager is not null)
            {
                _widgetManager.ApplyNewWidgetPlacement(
                    config,
                    new NewWidgetPlacementContext(
                        bounds is null
                            ? null
                            : new Windows.Graphics.RectInt32(
                                (int)Math.Round(bounds.Value.X),
                                (int)Math.Round(bounds.Value.Y),
                                Math.Max(1, (int)Math.Round(bounds.Value.Width)),
                                Math.Max(1, (int)Math.Round(bounds.Value.Height)))));
            }
            else
            {
                config.X = bounds?.X ?? 100;
                config.Y = bounds?.Y ?? 100;
                if (bounds is { } planned)
                {
                    config.Width = planned.Width;
                    config.Height = planned.Height;
                }
            }

            settings.Widgets.Add(config);
            created.Add(config);
        }

        return created;
    }

    private static DesktopOrganizationRecoveryJournal BuildJournal(DesktopOrganizationPlan plan)
    {
        return new DesktopOrganizationRecoveryJournal
        {
            TransactionId = plan.Id,
            CreatedWidgetIds = plan.Targets
                .Where(target => target.CreatesWidget)
                .Select(target => target.TargetWidgetId)
                .ToList(),
            Items = plan.Targets
                .SelectMany(target => target.Items.Select(item => new DesktopOrganizationRecoveryItem
                {
                    SourceScope = item.SourceScope,
                    Size = item.IsDirectory ? null : item.Size,
                    LastWriteTimeUtc = item.LastWriteTimeUtc,
                    SourcePath = item.SourcePath,
                    TargetWidgetId = target.TargetWidgetId,
                    DestinationPath = Path.Combine(target.TargetDirectoryPath, item.Name)
                }))
                .ToList()
        };
    }

    private static void ReserveDestinations(DesktopOrganizationRecoveryJournal journal)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DesktopOrganizationRecoveryItem item in journal.Items)
        {
            item.DestinationPath = FileService.GetAvailablePath(item.DestinationPath, reserved);
        }
    }

    private static void AddRulesForNewTargets(
        DesktopOrganizationPlan plan,
        ICollection<DesktopOrganizationRule> rules,
        IReadOnlyCollection<WidgetConfig>? widgets = null,
        IReadOnlyCollection<string>? deletedWidgetIds = null)
    {
        HashSet<string>? deletedSet = deletedWidgetIds is { Count: > 0 }
            ? deletedWidgetIds.ToHashSet(StringComparer.Ordinal)
            : null;
        HashSet<string>? liveFileWidgetIds = widgets is not null
            ? widgets
                .Where(w => w.WidgetKind == WidgetKind.File &&
                            (deletedSet is null || !deletedSet.Contains(w.Id)))
                .Select(w => w.Id)
                .ToHashSet(StringComparer.Ordinal)
            : null;

        var activeCategories = rules
            .Where(rule => liveFileWidgetIds is not null
                ? !string.IsNullOrWhiteSpace(rule.TargetWidgetId) && liveFileWidgetIds.Contains(rule.TargetWidgetId)
                : rule.IsEnabled)
            .SelectMany(rule => rule.CategoryIds)
            .Where(categoryId => !string.IsNullOrWhiteSpace(categoryId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (DesktopOrganizationTargetPlan target in plan.Targets.Where(target => target.CreatesWidget))
        {
            // Never auto-bind the catch-all "Other" bucket, user-renamed or custom
            // boxes (AutoBindCategoryRule = false), or duplicate active categories:
            // doing so would hijack future auto-organization of concrete categories.
            // Users can always configure custom rules explicitly.
            if (!target.AutoBindCategoryRule ||
                string.IsNullOrWhiteSpace(target.CategoryId) ||
                string.Equals(target.CategoryId, DesktopOrganizationCategoryIds.Other, StringComparison.Ordinal) ||
                !activeCategories.Add(target.CategoryId))
            {
                continue;
            }

            rules.Add(new DesktopOrganizationRule
            {
                TargetWidgetId = target.TargetWidgetId,
                CategoryIds = [target.CategoryId]
            });
        }
    }

    private static OrganizationHistoryEntry CreateHistory(
        DesktopOrganizationPlan plan,
        DesktopOrganizationRecoveryJournal journal,
        IReadOnlyCollection<string> createdDirectories)
    {
        var createdDirSet = new HashSet<string>(createdDirectories, StringComparer.OrdinalIgnoreCase);
        var targetsById = plan.Targets.ToDictionary(target => target.TargetWidgetId, StringComparer.Ordinal);
        return new OrganizationHistoryEntry
        {
            Id = plan.Id,
            ActionType = OrganizationActionType.DesktopOrganization,
            TransferMode = "Move",
            CanUndo = journal.Items.Any(item => item.Completed),
            WidgetName = "Desktop organization",
            Targets = plan.Targets.Select(target => new OrganizationHistoryTarget
            {
                WidgetId = target.TargetWidgetId,
                WidgetName = target.SuggestedDisplayName,
                DirectoryPath = target.TargetDirectoryPath,
                WasCreated = target.CreatesWidget,
                DirectoryWasCreated = createdDirSet.Contains(target.TargetDirectoryPath)
            }).ToList(),
            Items = journal.Items
                .Where(item => item.Completed)
                .Select(item => new OrganizationHistoryItem
            {
                Name = Path.GetFileName(item.DestinationPath),
                SourcePath = item.SourcePath,
                DestinationPath = item.DestinationPath,
                TargetWidgetId = item.TargetWidgetId,
                TargetWidgetName = targetsById[item.TargetWidgetId].SuggestedDisplayName,
                SourceScope = item.SourceScope,
                Size = item.Size,
                LastWriteTimeUtc = item.LastWriteTimeUtc,
                // The receipt captured at move time travels with the history:
                // undo must verify against the object that was moved, not
                // whatever later occupies the destination path.
                DestinationIdentity = item.DestinationIdentity
                }).ToList()
        };
    }

    private static DesktopOrganizationPlan CreateCommittedPlan(
        DesktopOrganizationPlan plan,
        DesktopOrganizationRecoveryJournal journal)
    {
        var completedPathsByTarget = journal.Items
            .Where(item => item.Completed)
            .GroupBy(item => item.TargetWidgetId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(item => item.SourcePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);
        return new DesktopOrganizationPlan
        {
            Id = plan.Id,
            DesktopPath = plan.DesktopPath,
            StorageRootPath = plan.StorageRootPath,
            ExcludedItems = plan.ExcludedItems.ToList(),
            Targets = plan.Targets
                .Where(target => completedPathsByTarget.ContainsKey(target.TargetWidgetId))
                .Select(target => target.CloneWith(
                    target.TargetWidgetId,
                    target.SuggestedDisplayName,
                    target.TargetDirectoryPath,
                    target.CreatesWidget,
                    target.Items.Where(item =>
                        completedPathsByTarget[target.TargetWidgetId].Contains(
                            item.SourcePath))))
                .Where(target => target.Items.Count > 0)
                .ToList()
        };
    }

    private static DesktopOrganizationRetainedItem CreateRetainedItem(
        DesktopOrganizationFileSnapshot item,
        Exception exception)
    {
        if (exception is FileService.FileTransferPartialFailureException { InnerException: { } cause })
            exception = cause;
        DesktopOrganizationRetentionReason reason = exception switch
        {
            DesktopOrganizationSourceChangedException =>
                DesktopOrganizationRetentionReason.SourceChanged,
            OperationCanceledException => DesktopOrganizationRetentionReason.Canceled,
            UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070005) } =>
                DesktopOrganizationRetentionReason.AccessDenied,
            FileNotFoundException or DirectoryNotFoundException =>
                DesktopOrganizationRetentionReason.Unavailable,
            IOException ioException when IsSharingViolation(ioException) =>
                DesktopOrganizationRetentionReason.InUse,
            IOException => DesktopOrganizationRetentionReason.Unavailable,
            _ => DesktopOrganizationRetentionReason.TransferFailed
        };
        return new DesktopOrganizationRetainedItem(
            item.SourcePath,
            item.Name,
            reason,
            exception.Message,
            item.SourceScope);
    }

    private static bool IsSharingViolation(IOException exception)
    {
        int code = exception.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    /// <summary>
    /// Captures the object identity at the item's final resting path right
    /// after a physical move completed (files and directories alike). For a
    /// forward journal that path is the organization destination; for an undo
    /// journal it is the restore path. Recovery may only move the item again
    /// while the object at that path still carries this identity; a failed
    /// capture leaves it null, which means no automatic authority.
    /// </summary>
    private static void RecordDestinationIdentity(DesktopOrganizationRecoveryItem item) =>
        RecordDestinationIdentity(item, item.DestinationPath);

    internal static void RecordDestinationIdentity(
        DesktopOrganizationRecoveryItem item,
        string path)
    {
        // Captures only the object identity. The Size/LastWriteTimeUtc
        // snapshot keeps the values from organization time — they are the
        // conjunction baseline, so a file whose content changed after the
        // move (same object id, different size/mtime) still fails the match.
        if (FileService.TryCaptureSourceIdentity(path) is not { } identity ||
            identity.FileId is not { } fileId)
        {
            item.DestinationIdentity = null;
            return;
        }

        item.DestinationIdentity = new DesktopOrganizationDestinationIdentity
        {
            VolumeSerialNumber = identity.VolumeSerialNumber,
            FileIdHigh = fileId.High,
            FileIdLow = fileId.Low,
        };
        if (Directory.Exists(path))
        {
            // Cross-volume directory copies create a fresh target folder whose
            // LastWriteTimeUtc updates as child entries are populated. Refresh
            // the baseline at completion so Undo and crash recovery match the
            // completed destination folder while still catching later edits.
            item.LastWriteTimeUtc = identity.LastWriteTimeUtc;
        }
    }

    private async Task RebaseCompletedShortcutsAndSaveJournalAsync(
        DesktopOrganizationRecoveryJournal journal,
        bool isRestore)
    {
        (string SourcePath, string DestinationPath)[] movedPairs = isRestore
            ? journal.Items
                .Where(item => item.Completed && !string.IsNullOrWhiteSpace(item.RestorePath))
                .Select(item => (item.DestinationPath, item.RestorePath!))
                .ToArray()
            : journal.Items
                .Where(item => item.Completed)
                .Select(item => (item.SourcePath, item.DestinationPath))
                .ToArray();
        if (movedPairs.Length == 0)
        {
            return;
        }

        List<DesktopOrganizationRecoveryItem> shortcutCandidates = journal.Items
            .Where(candidate =>
            {
                if (!candidate.Completed)
                {
                    return false;
                }

                string finalPath = isRestore
                    ? candidate.RestorePath ?? string.Empty
                    : candidate.DestinationPath;
                return Path.GetExtension(finalPath).Equals(".lnk", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
        if (shortcutCandidates.Count == 0)
        {
            return;
        }

        foreach (DesktopOrganizationRecoveryItem candidate in shortcutCandidates)
        {
            candidate.ShortcutRebaseInProgress = true;
        }

        await _recoveryStore.SaveAsync(journal);

        IReadOnlySet<string> rewrittenShortcuts = await Task.Run(
            () => Helpers.ShortcutHelper.RebaseMovedShortcuts(movedPairs),
            CancellationToken.None);

        foreach (DesktopOrganizationRecoveryItem item in shortcutCandidates)
        {
            item.ShortcutRebaseInProgress = false;
            string finalPath = isRestore
                ? item.RestorePath ?? string.Empty
                : item.DestinationPath;
            if (string.IsNullOrWhiteSpace(finalPath) ||
                !rewrittenShortcuts.Contains(finalPath))
            {
                continue;
            }

            if (FileService.TryCaptureSourceIdentity(finalPath) is { } current)
            {
                item.Size = current.Length;
                item.LastWriteTimeUtc = current.LastWriteTimeUtc;
            }
            else if (File.Exists(finalPath))
            {
                var info = new FileInfo(finalPath);
                item.Size = info.Length;
                item.LastWriteTimeUtc = info.LastWriteTimeUtc;
            }

            RecordDestinationIdentity(item, finalPath);
        }

        await _recoveryStore.SaveAsync(journal);
    }

    internal Task<DesktopOrganizationRecoveryJournal?> LoadPendingRecoveryJournalAsync() =>
        _recoveryStore.LoadAsync();

    private static bool EntryExists(string path) =>
        File.Exists(path) || Directory.Exists(path);

    private static void RemoveEmptyCreatedDirectories(IEnumerable<string> directories)
    {
        foreach (string directory in directories
                     .OrderByDescending(path => path.Length))
        {
            try
            {
                if (Directory.Exists(directory) &&
                    !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class DesktopOrganizationSourceChangedException(string itemName)
        : IOException($"The desktop item changed after it was scanned: {itemName}");
}

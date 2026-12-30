using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Services;

public sealed partial class DesktopAutoOrganizationWatcher
{
    // Keep the original field names readable for pre-migration queues.
    internal readonly record struct PendingPublicShortcut(
        long Size, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc, FileIdentity? Identity,
        DateTimeOffset? EnabledSince)
    {
        internal StableFileFingerprint Fingerprint => new(Size, LastWriteTimeUtc, CreationTimeUtc, Identity);
    }

    private static bool MatchesPublicSource(DesktopOrganizationFileSnapshot item, StableFileFingerprint file) =>
        item is { IsEligible: true, IsDirectory: false, SourceScope: DesktopOrganizationSourceScope.Public } &&
        item.Size == file.Size && item.LastWriteTimeUtc == file.LastWriteTimeUtc &&
        item.SourceIdentity is { } stamp && file.Identity is { } id &&
        stamp.Volume == id.VolumeSerialNumber && stamp.Low == id.FileIndex && stamp.High == id.High &&
        (stamp.CreationTimeUtc ?? DateTime.MinValue) == file.CreationTimeUtc;

    private readonly object _reviewGate = new();
    private Dictionary<string, PendingPublicShortcut>? _reviews;
    private int _reviewGeneration;
    internal event Action<int>? PublicReviewRequested;

    private async Task RoutePublicShortcutAsync(DesktopAutoOrganizationWorkItem work,
        DesktopOrganizationFileSnapshot item, StableFileFingerprint fingerprint, WidgetConfig target,
        CancellationToken token)
    {
        string path = work.Path;
        string destination = target.MappedFolderPath!;
        bool Current()
        {
            var settings = _settingsService.Settings;
            return !_disposed && !token.IsCancellationRequested && CanAutoOrganize(true, work) &&
                _states.IsCurrent(work, DesktopAutoOrganizationItemState.Processing) &&
                _ruleResolver.Resolve(item, settings.DesktopOrganization.DesktopOrganizationRules,
                    settings.WidgetLayout.Widgets)?.TargetWidgetId == target.Id &&
                settings.WidgetLayout.Widgets.Any(widget => widget.Id == target.Id &&
                    string.Equals(widget.MappedFolderPath, destination, StringComparison.OrdinalIgnoreCase)) &&
                TryCaptureFileFingerprint(path, out var now) && now == fingerprint;
        }

        if (!Current())
        {
            MarkIgnored(work);
            return;
        }
        if (!Directory.Exists(destination)) throw new OrganizerService.MappedFolderUnavailableException(destination);
        if (FileService.PathsOverlap(destination, _desktopPath) || FileService.PathsOverlap(destination, _publicDesktopPath))
        {
            MarkIgnored(work);
            return;
        }

        // Avoid creating a journal or starting a cross-volume copy if the
        // source is known to need interactive Shell handling.
        if (FileService.NeedsPublicShortcutApproval(path))
        {
            if (Current()) QueuePublicReview(path, fingerprint);
            MarkIgnored(work);
            return;
        }

        // Preserve Public scope in the journal and in undo. A normal managed
        // drop would lose that information and could not request consent on undo.
        var plan = new DesktopOrganizationPlan
        {
            DesktopPath = _desktopPath, PublicDesktopPath = _publicDesktopPath,
            IncludePersonalDesktop = false, IncludePublicDesktop = true,
            StorageRootPath = SettingsService.NormalizeManagedStorageRootPath(
                _settingsService.Settings.FileWidget.DefaultManagedStorageRootPath),
            SourceItems = [item],
            Targets = [new DesktopOrganizationTargetPlan
            {
                SourceBucketId = target.Id, TargetWidgetId = target.Id, SuggestedDisplayName = target.Name,
                CategoryId = item.CategoryId, TargetDirectoryPath = destination, AutoBindCategoryRule = false,
                Items = [item]
            }]
        };
        var transaction = _organizerService.CreateSilentPublicTransaction(Current);
        DesktopOrganizationExecutionResult result;
        try
        {
            result = await transaction.ExecuteAsync(plan, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            MarkIgnored(work);
            return;
        }
        if (result.CompletedItems.Count == 0)
        {
            var reason = result.RetainedItems.FirstOrDefault()?.Reason;
            if (reason == DesktopOrganizationRetentionReason.AccessDenied && Current())
                QueuePublicReview(path, fingerprint);
            else if (reason is DesktopOrganizationRetentionReason.InUse or DesktopOrganizationRetentionReason.Unavailable)
                throw new IOException("Public shortcut or destination is temporarily unavailable.");
            else if (reason == DesktopOrganizationRetentionReason.TransferFailed)
                throw new IOException("Public shortcut transfer did not complete.");
            MarkIgnored(work);
            return;
        }

        _states.MarkTerminal(work, DesktopAutoOrganizationItemState.Completed);
        RemoveFromBaseline(path);
        _targetUnavailableNotifiedWidgetIds.TryRemove(target.Id, out _);
        try { await _widgetManager.RefreshFileWidgetAsync(target.Id); }
        catch (Exception ex) { App.Log($"[DesktopAutoOrganization] Public widget refresh failed: {ex.Message}"); }
        try { ItemOrganized?.Invoke(new(result.History.Id, item.Name, target.Id, target.Name)); }
        catch (Exception ex) { App.Log($"[DesktopAutoOrganization] Public notification failed: {ex.Message}"); }
    }

    // Store names and identities only. The queue never supplies source paths,
    // destinations or elevation authority. A fresh scan supplies all three.
    private string ReviewPath => Path.Combine(_settingsService.DataDirectoryPath, "desktop-public-review.json");

    private Dictionary<string, PendingPublicShortcut> ReviewsLocked()
    {
        if (_reviews is not null) return _reviews;
        _reviews = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ReviewPath) && JsonSerializer.Deserialize(File.ReadAllText(ReviewPath),
                DesktopRecoveryJsonContext.Default.PublicShortcutReviews) is { } saved)
                foreach (var pair in saved)
                    if (pair.Key == Path.GetFileName(pair.Key) &&
                        DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(pair.Key))
                        _reviews[pair.Key] = pair.Value;
        }
        catch (Exception ex) { App.Log($"[DesktopAutoOrganization] Pending review read failed: {ex.Message}"); }
        return _reviews;
    }

    private void SaveReviewsLocked()
    {
        try
        {
            string json = JsonSerializer.Serialize(ReviewsLocked(),
                DesktopRecoveryJsonContext.Default.PublicShortcutReviews);
            // This runs on the watcher, never the XAML thread. Persist before
            // notifying so a cold notification activation sees the same batch.
            Task.Run(() => ResilientJsonStore.SaveAsync(ReviewPath, json)).GetAwaiter().GetResult();
        }
        catch (Exception ex) { App.Log($"[DesktopAutoOrganization] Pending review save failed: {ex.Message}"); }
    }

    private bool IsPendingReview(string path, StableFileFingerprint file)
    {
        lock (_reviewGate)
            return ReviewsLocked().TryGetValue(Path.GetFileName(path), out var old) && old.Fingerprint == file;
    }

    private void ForgetPublicReview(string path)
    {
        if (!IsUnderPublicDesktop(path)) return;
        lock (_reviewGate)
            if (ReviewsLocked().Remove(Path.GetFileName(path))) SaveReviewsLocked();
    }

    private void QueuePublicReview(string path, StableFileFingerprint file)
    {
        int generation;
        lock (_reviewGate)
        {
            var reviews = ReviewsLocked();
            string name = Path.GetFileName(path);
            if (_sources.Public is not { } activation ||
                (reviews.TryGetValue(name, out var previous) && previous.Fingerprint == file)) return;
            reviews[name] = new(file.Size, file.LastWriteTimeUtc, file.CreationTimeUtc, file.Identity, activation.Since);
            SaveReviewsLocked();
            generation = ++_reviewGeneration;
        }
        _ = NotifyReviewAsync(generation);
    }

    private async Task NotifyReviewAsync(int generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _lifetimeCts.Token);
            if (generation != Volatile.Read(ref _reviewGeneration) || !IsPublicAutoActive || _disposed) return;
            int count = GetPendingReviews().Count;
            if (count > 0 && generation == Volatile.Read(ref _reviewGeneration) && IsPublicAutoActive && !_disposed)
                PublicReviewRequested?.Invoke(count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.Log($"[DesktopAutoOrganization] Review notification failed: {ex.Message}"); }
    }

    internal IReadOnlySet<string> GetPendingReviews(
        IReadOnlyCollection<DesktopOrganizationFileSnapshot>? scanned = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsPublicAutoActive || _sources.Public is not { } activation ||
            string.IsNullOrWhiteSpace(_publicDesktopPath)) return paths;
        KeyValuePair<string, PendingPublicShortcut>[] saved;
        lock (_reviewGate) saved = ReviewsLocked().ToArray();
        if (saved.Length == 0) return paths;
        var byPath = scanned?.ToDictionary(item => item.SourcePath, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, review) in saved)
        {
            // A live arrival can preserve an old creation time. Only legacy
            // entries without a recorded activation have to use that heuristic.
            if (review.EnabledSince is { } since ? since != activation.Since :
                review.CreationTimeUtc <= activation.Since.UtcDateTime) continue;
            string path = Path.Combine(_publicDesktopPath, name);
            if (!TryCaptureFileFingerprint(path, out var now) || now != review.Fingerprint) continue;
            var item = byPath is null ? _scanner.CreatePublicShortcutOrganizationSnapshot(path)
                : byPath.GetValueOrDefault(path);
            if (item is null || !MatchesPublicSource(item, now)) continue;

            var settings = _settingsService.Settings;
            var layout = settings.WidgetLayout;
            var rule = _ruleResolver.Resolve(item, settings.DesktopOrganization.DesktopOrganizationRules, layout.Widgets);
            if (rule is null || layout.DeletedWidgetIds.Contains(rule.TargetWidgetId)) continue;
            var destination = layout.Widgets.FirstOrDefault(w => w.Id == rule.TargetWidgetId)?.MappedFolderPath;
            if (string.IsNullOrWhiteSpace(destination) || !Directory.Exists(destination) ||
                FileService.PathsOverlap(destination, _desktopPath) || FileService.PathsOverlap(destination, _publicDesktopPath))
                continue;
            paths.Add(path);
        }
        if (_sources.Public != activation || !IsPublicAutoActive) paths.Clear();
        return paths;
    }
}

using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private bool UsesKindClassification => UsesStackProjection && AutoStacking &&
        FileStackGroupBy == SettingsService.FileStackGroupByKind;

    private CancellationTokenSource? _kindPass;
    private bool _kindDirty = true;
    private bool _kindStartQueued;
    private readonly HashSet<WidgetItem> _kindTargetChanges = [];

    private readonly record struct KindRequest(WidgetItem Item, string Path, string Target,
        FileThumbnailStamp Stamp, DateTime Created, DateTime Modified)
    {
        internal static KindRequest Capture(WidgetItem item) =>
            new(item, item.Path, item.IsShortcut ? item.TargetPath : "", item.CaptureThumbnailStamp(),
                item.CreatedAt, item.LastModified);
    }

    // The directory stream owns these unbound items until it returns. The
    // first projection therefore has its final common categories without a
    // single property-store query or a second classification pass per tile.
    private static void ClassifySnapshot(IReadOnlyList<WidgetItem> items, CancellationToken token)
    {
        var catalog = FileKindCatalog.Read();
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.IsFolder || item.IsShortcut || item.IsCloudUnhydrated) continue;
            var decision = catalog.Resolve(item.Path);
            item.ShellKind = decision.Kind;
            item.IsShellKindLoaded = !decision.RequiresInstance;
        }
    }

    private void InvalidateClassification()
    {
        _kindDirty = true;
        _kindTargetChanges.Clear();
        _kindPass?.Cancel();
    }

    private void ScheduleClassification()
    {
        if (_dispatcherQueue is null || _isDisposed || _isIconHydrationDormant ||
            !UsesKindClassification || _kindStartQueued || _kindPass is not null || (!_kindDirty && _kindTargetChanges.Count == 0)) return;
        _kindStartQueued = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, StartClassification);
    }

    private void StartClassification()
    {
        _kindStartQueued = false;
        if (_isDisposed || _isIconHydrationDormant || _kindPass is not null || !UsesKindClassification) return;
        var requests = new List<KindRequest>();
        HashSet<string>? manual = null;
        foreach (var pair in _stackMemberOverrides)
        {
            if (!pair.Key.StartsWith("Manual:", StringComparison.Ordinal)) continue;
            (manual ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(pair.Value);
        }

        // Collection changes invalidate the entire pass, so a full scan
        // requires no per-item Items.Contains call on admission or delivery.
        IEnumerable<WidgetItem> scope = _kindDirty ? Items : _kindTargetChanges;
        foreach (var item in scope)
        {
            if (item.IsFolder || item.IsCloudUnhydrated || item.IsShellKindLoaded ||
                (item.IsShortcut && string.IsNullOrWhiteSpace(item.TargetPath)) ||
                manual?.Contains(item.Path) == true) continue;
            requests.Add(KindRequest.Capture(item));
        }
        _kindDirty = false;
        _kindTargetChanges.Clear();
        if (requests.Count == 0) return;
        var cancellation = _kindPass = new CancellationTokenSource();
        _ = RunClassificationAsync(requests, cancellation);
    }

    private async Task RunClassificationAsync(List<KindRequest> requests, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // Prefer the visible exceptions, keep at most two native queries
            // outstanding globally, and post compact deltas at low priority.
            var visible = new HashSet<WidgetItem>(_visibleIconItems);
            await Task.Run(async () =>
            {
                var catalog = FileKindCatalog.Read();
                var prioritized = requests.OrderByDescending(r => visible.Contains(r.Item));
                foreach (var batch in prioritized.Chunk(64))
                {
                    token.ThrowIfCancellationRequested();
                    var values = new string[batch.Length];
                    for (int i = 0; i < batch.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var request = batch[i];
                        var decision = catalog.Resolve(request.Path);
                        bool target = !string.IsNullOrEmpty(request.Target);
                        values[i] = target || decision.RequiresInstance
                            ? await FileService.ReadInstanceKindAsync(target ? request.Target : request.Path,
                                target, decision.Kind, token).ConfigureAwait(false)
                            : decision.Kind;
                    }
                    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_dispatcherQueue!.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        try
                        {
                            if (!token.IsCancellationRequested && !_isDisposed && !_isIconHydrationDormant &&
                                ReferenceEquals(_kindPass, cancellation) && UsesKindClassification)
                                ApplyClassification(batch, values);
                            applied.TrySetResult();
                        }
                        catch (Exception error) { applied.TrySetException(error); }
                    })) return;
                    await applied.Task.WaitAsync(token).ConfigureAwait(false);
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { App.Log($"[FileKind] Classification failed: {error.Message}"); }
        finally
        {
            if (ReferenceEquals(_kindPass, cancellation)) _kindPass = null;
            cancellation.Dispose();
            ScheduleClassification();
        }
    }

    private void ApplyClassification(KindRequest[] batch, string[] values)
    {
        bool changed = false;
        for (int i = 0; i < batch.Length; i++)
        {
            var request = batch[i];
            var item = request.Item;
            if (request != KindRequest.Capture(item)) continue;
            var before = WidgetStackGroupingService.ResolveCategory(item, FileStackGroupBy);
            item.ShellKind = values[i];
            item.IsShellKindLoaded = true;
            changed |= before != WidgetStackGroupingService.ResolveCategory(item, FileStackGroupBy);
        }
        if (changed) QueueStackDisplayRebuild();
    }
}

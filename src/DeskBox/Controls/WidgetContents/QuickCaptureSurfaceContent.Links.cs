using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private Microsoft.UI.Dispatching.DispatcherQueue? _taskUiQueue;
    private int _linkRevision;
    private int _linkRefreshQueued;
    private void AttachTaskLinks()
    {
        _taskUiQueue = DispatcherQueue;
        TodoWidgetStore.StoreChanged -= TasksChanged;
        TodoWidgetStore.StoreChanged += TasksChanged;
        _ = RefreshTaskCountsAsync();
    }

    private void DetachTaskLinks()
    {
        TodoWidgetStore.StoreChanged -= TasksChanged;
        _taskUiQueue = null;
        Interlocked.Increment(ref _linkRevision);
    }

    private void TasksChanged(string path, string id)
    {
        if (Interlocked.Exchange(ref _linkRefreshQueued,1) != 0) return;
        if (_taskUiQueue?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _linkRefreshQueued,0);
            if (!_isDisposed && IsLoaded && _isWindowVisible) _ = RefreshTaskCountsAsync();
        }) != true) Interlocked.Exchange(ref _linkRefreshQueued,0);
    }

    private async Task RefreshTaskCountsAsync()
    {
        int revision = Interlocked.Increment(ref _linkRevision);
        try
        {
            if (_isDisposed || RelatedManager is not { } manager) return;
            var counts = await manager.GetLocalTaskLinkCountsAsync();
            if (!_isDisposed && revision == _linkRevision)
            {
                ViewModel.ApplyTaskLinks(counts);
                UpdateDetailLinks();
            }
        }
        catch (Exception e) { App.Log($"[QuickCapture] Task links unavailable hr=0x{e.HResult:X8}"); }
    }

    private void DetailTaskLinks_SizeChanged(object sender, SizeChangedEventArgs args) => PositionLinks();

    private void PositionLinks()
    {
        if (DetailTaskLinks is null || DetailTimestampText is null) return;
        double gap = DetailTaskLinks.Visibility == Visibility.Collapsed ? 4 : DetailTaskLinks.ActualWidth + 8;
        DetailTimestampText.Margin = new Thickness(8,0,gap,0);
    }

    private void UpdateDetailLinks()
    {
        if (DetailTaskLinks is null) return;
        DetailTaskLinks.Visibility = _detailItem is null || _isDetailEditing ? Visibility.Collapsed : Visibility.Visible;
        PositionLinks();
        if (_detailItem is not null)
        {
            DetailTaskLinks.Content = _detailItem.RelatedTasksText;
            ContentActionBar.Name(DetailTaskLinks, _detailItem.RelatedTasksText);
        }
    }

    private bool ConfirmTaskDrop(IReadOnlyList<TodoItem> source, string? listId, bool pin)
    {
        if (_isDisposed || !IsLoaded || RelatedManager is not { } manager) return false;
        var rows = source.Where(t => !t.IsDeleted).Select(TodoWidgetStore.CloneItem).ToArray();
        if (rows.Length == 0) return false;
        var panel = new StackPanel { Spacing = 6 };
        var dialog = new ContentChoicePanel(ResponsiveContentGrid, panel,
            T("Todo.Menu.ConvertToQuickCapture"), T("Common.Cancel"));
        var text = new TextBlock
        {
            Text = string.Join("\n", rows.Select(t => "• " + t.Text)),
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(text);
        var pinned = new CheckBox { Content = T("QuickCapture.Pin"), IsChecked = pin };
        var snapshot = new CheckBox { Content = T("Content.CopySnapshot") };
        panel.Children.Add(pinned);
        panel.Children.Add(snapshot);
        var create = new Button { Content = T("Content.CreateNote") };
        snapshot.Click += (_, _) => create.Content = T(snapshot.IsChecked == true ? "Content.CopySnapshot" : "Content.CreateNote");
        create.Click += async (_, _) =>
        {
            if (_isDisposed || dialog.Busy) return;
            dialog.Busy = true;
            create.IsEnabled = false;
            bool forcePin = pinned.IsChecked == true;
            try
            {
                var ids = await manager.CreateNoteLinksAsync(rows, forcePin, listId, snapshot.IsChecked == true);
                if (ids.Length == 0)
                {
                    dialog.Hide();
                    if (!_isDisposed) NoteResult.Show(T("Content.Conflict"));
                    return;
                }
                if (forcePin) await ViewModel.SetPinnedAsync(ids, true);
                dialog.Hide();
                if (_isDisposed) return;
                NoteResult.Show(_localizationService.Format("Todo.ConvertedToQuickCaptureCount", ids.Length),
                    T("Common.Open"), () => _ = RunAsync(() => RevealSavedNoteAsync(ids[0])));
            }
            catch (Exception error)
            {
                App.Log($"[QuickCapture] Task drop failed hr=0x{error.HResult:X8}");
                text.Text = T(error.Message is "note.partial" or "todo.unavailable" ? "Content.Conflict" : "Content.WriteFailed");
                dialog.Busy = false;
                create.IsEnabled = true;
            }
        };
        dialog.Present(create);
        return true;
    }

    private void BuildDetailTask_Click(object sender, RoutedEventArgs args)
    {
        if (_detailItem is { } item) _ = ConvertItemsToTodoWithFeedbackAsync([item]);
    }

    private void BuildTask_Click(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: QuickCaptureItemViewModel item })
            _ = ConvertItemsToTodoWithFeedbackAsync([item]);
    }

    private void ReviewChecklistChanges(ChecklistReview review)
    {
        if (_isDisposed || RelatedManager is not { } manager) return;
        var description = new TextBlock
        {
            Text = T("Content.InlineChecklistCheck") + "\n\n" + string.Join("\n", review.Edits.Select(
                change => (change.Done ? "☐ → ☑  " : "☑ → ☐  ") + change.Label)),
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new ContentChoicePanel(ResponsiveContentGrid, description,
            T("Content.InlineChecklist"), T("Common.Cancel"));
        var save = new Button { Content = T("Common.Save") };
        save.Click += async (_, _) =>
        {
            if (_isDisposed || dialog.Busy) return;
            dialog.Busy = true;
            save.IsEnabled = false;
            try
            {
                var written = await manager.ApplyReviewedChecksAsync(review);
                dialog.Hide();
                if (_isDisposed) return;
                if (written is null)
                {
                    NoteResult.Show(T("Content.Conflict"));
                    return;
                }
                var undo = CreateSingleExecutionUndoAction(async () =>
                {
                    var restored = await ViewModel.CaptureService.ApplyChecklistReviewAsync(written, review.Source.Body);
                    if (!_isDisposed) NoteResult.Show(T(restored is null ? "Content.Conflict" : "Common.Undone"));
                });
                _lastUndoAction = undo;
                NoteResult.Show(T("QuickCapture.Saved"), T("Common.Undo"), () => _ = RunAsync(undo));
            }
            catch (Exception e)
            {
                App.Log($"[QuickCapture] Checklist commit failed hr=0x{e.HResult:X8}");
                dialog.Hide();
                if (!_isDisposed) NoteResult.Show(T(e.Message == "note.read_only" ? "Content.ReadOnly" : "Content.WriteFailed"));
            }
        };
        dialog.Present(save);
    }

    private async Task PreviewTaskLinksAsync(IReadOnlyList<QuickCaptureItemViewModel> items,
        IReadOnlyList<NoteAction>? suggestions = null)
    {
        if (RelatedManager is not { } manager || items.Count == 0) return;
        await FlushPendingDetailSaveAsync();
        if (_isDisposed || _detailHasUnsavedChanges) return;
        var notes = items.Select(item => item.ToModel()).Where(n => !n.IsDeleted).ToArray();
        if (notes.Length == 0) return;

        await TaskLinkPicker.ShowAsync(ResponsiveContentGrid, manager, _localizationService, notes,
            Complete, text => NoteResult.Show(text), suggestions, ReviewChecklistChanges);

        void Complete(NoteLinkResult batch)
        {
            if (_isDisposed || batch.FirstId is not { } first) return;
            Func<Task>? retract = null;
            if (batch.Created.Count > 0)
            {
                retract = CreateSingleExecutionUndoAction(async () =>
                {
                    int removed = await manager.UndoTaskLinksAsync(batch);
                    if (_isDisposed) return;
                    NoteResult.Show(removed == batch.Created.Count ? T("Common.Undone") : T("Content.PreservedEdits"));
                });
                _lastUndoAction = retract;
            }
            NoteResult.Show(_localizationService.Format("Content.LinkedCount", batch.Created.Count + batch.Existing.Count),
                T("Common.Open"), () => _ = RunAsync(() => manager.ShowTodoReminderTargetAsync(batch.WidgetId, first, false)),
                T("Common.Undo"), retract is null ? null : () => _ = RunAsync(retract));
        }
    }
}

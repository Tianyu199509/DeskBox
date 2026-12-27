using DeskBox.Models;
using DeskBox.Helpers;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private void ShowDroppedTaskResult(NoteLinkResult batch)
    {
        if (_isDisposed || batch.FirstId is not { } first || LinkManager is not { } manager ||
            ViewModel is not { } vm) return;
        async void Undo()
        {
            try
            {
                int removed = await manager.UndoTaskLinksAsync(batch);
                if (!_isDisposed) TaskResult.Show(TaskLabel(removed == batch.Created.Count
                    ? "Common.Undone" : "Content.PreservedEdits"));
            }
            catch (Exception e) { TaskError(e); }
        }
        TaskResult.Show(vm.Localization.Format("Content.LinkedCount", batch.Created.Count + batch.Existing.Count),
            TaskLabel("Common.Open"), () => _ = OpenDetailItemAsync(first), TaskLabel("Common.Undo"),
            batch.Created.Count == 0 ? null : Undo);
    }

    private void OpenNoteLink_Click(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: TodoItemViewModel item } && item.Item.LinkedNoteIds?.FirstOrDefault() is { } id)
            _ = OpenLinkedNoteAsync(id);
    }

    private async Task OpenLinkedNoteAsync(string id)
    {
        if (LinkManager is not { } manager || _isDisposed) return;
        try
        {
            if (await manager.RevealLinkedNoteAsync(id)) return;
            if (!_isDisposed) TaskResult.Show(TaskLabel("Content.MissingNote"));
        }
        catch (Exception e) { TaskError(e); }
    }

    private async Task ShowNoteOptionsAsync(IReadOnlyList<TodoItemViewModel> selected)
    {
        if (LinkManager is not { } manager || ViewModel is not { } vm || selected.Count == 0 || _isDisposed) return;
        try
        {
            var sources = selected.Where(row => !row.Item.IsDeleted && !string.IsNullOrWhiteSpace(row.Text))
                .Select(row => TodoWidgetStore.CloneItem(row.Item)).ToArray();
            if (sources.Length == 0) return;
            var menu = new MenuFlyout();
            FrameworkElement anchor = vm.IsDetailPageOpen && DetailConvertToQuickCaptureButton is not null
                ? DetailConvertToQuickCaptureButton : TodoListView;
            if (sources.Length == 1 && manager.HasNoteDestination)
            {
                var source = sources[0];
                var notes = await manager.GetLinkableNotesAsync();
                if (_isDisposed || !IsLoaded || vm.FindItem(source.Id) is null) return;
                foreach (string id in source.LinkedNoteIds ?? [])
                {
                    QuickCaptureItem? linked = notes.FirstOrDefault(n => n.Id == id);
                    var name = linked is null ? TaskLabel("Content.MissingNote") : NoteDisplayTitle(linked);
                    if (linked is not null) ContentActionBar.Command(menu, name, () => _ = OpenLinkedNoteAsync(id));
                    ContentActionBar.Command(menu, TaskLabel("Content.Unlink") + " · " + name,
                        () => _ = UpdateLinkAsync(source,id,false));
                }
                if (notes.Length > 0)
                {
                    ContentActionBar.Command(menu, TaskLabel("Content.LinkExisting"),
                        () => DispatcherQueue.TryEnqueue(() => PickNote(anchor,source,notes)));
                }
            }
            ContentActionBar.Command(menu, TaskLabel(manager.HasNoteDestination ? "Content.CreateNote" : "Content.EnableNotes"),
                () => _ = SaveNoteLinksAsync(sources,false));
            ContentActionBar.Command(menu, TaskLabel("Content.CopySnapshot"), () => _ = SaveNoteLinksAsync(sources,true));
            menu.ShowAt(anchor);
        }
        catch (Exception e) { TaskError(e); }
    }

    private string NoteDisplayTitle(QuickCaptureItem note)
    {
        string text = note.Title ?? note.Body;
        int end = text.IndexOfAny(['\r','\n']);
        string first = text[..Math.Min(60,end < 0 ? text.Length : end)].Trim();
        return first.Length > 0 ? first : TaskLabel("QuickCapture.Untitled");
    }

    private void PickNote(FrameworkElement anchor, TodoItem task, QuickCaptureItem[] notes)
    {
        if (!anchor.IsLoaded) return;
        var search = new TextBox { PlaceholderText = TaskLabel("QuickCapture.SearchPlaceholder") };
        var list = new ListView { MaxHeight = 230, IsItemClickEnabled = true };
        var panel = new StackPanel { Width = 230, Spacing = 6 };
        panel.Children.Add(search);
        panel.Children.Add(list);
        var flyout = new ContentChoicePanel(RootGrid,panel,TaskLabel("Content.LinkExisting"),TaskLabel("Common.Cancel"));
        void Populate()
        {
            var visible = notes.Where(n => task.LinkedNoteIds?.Contains(n.Id) != true &&
                (string.IsNullOrWhiteSpace(search.Text) ||
                 n.Title?.Contains(search.Text, StringComparison.OrdinalIgnoreCase) == true ||
                 n.Body.Contains(search.Text, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(n => n.UpdatedAt).Take(60);
            list.ItemsSource = visible.Select(n => (object)new TextBlock
            {
                Text = NoteDisplayTitle(n), MaxLines = 2, TextWrapping = TextWrapping.Wrap, Tag = n.Id
            }).ToArray();
        }
        search.TextChanged += (_,_) => Populate();
        list.ItemClick += (_,e) =>
        {
            if (e.ClickedItem is TextBlock { Tag: string id })
            {
                flyout.Hide();
                _ = UpdateLinkAsync(task,id,true);
            }
        };
        Populate();
        flyout.Present();
    }

    private async Task UpdateLinkAsync(TodoItem source, string id, bool link)
    {
        if (ViewModel is not { } vm || vm.FindItem(source.Id) is not { } row || row.UpdatedAt != source.UpdatedAt)
        {
            TaskResult.Show(TaskLabel("Content.Conflict"));
            return;
        }
        try
        {
            if (!await vm.SetNoteReferenceAsync(row.Item, id, link, localEditor:true)) return;
            if (!_isDisposed) TaskResult.Show(TaskLabel(link ? "Content.Linked" : "Content.Unlinked"),
                TaskLabel("Common.Undo"), () => _ = UpdateLinkAsync(TodoWidgetStore.CloneItem(row.Item),id,!link));
        }
        catch (Exception e) { TaskError(e); }
    }

    private async Task SaveNoteLinksAsync(TodoItem[] source, bool snapshot)
    {
        if (LinkManager is not { } manager || ViewModel is not { } vm) return;
        try
        {
            var ids = await manager.CreateNoteLinksAsync(source, false, vm.WidgetId, snapshot);
            if (_isDisposed) return;
            if (ids.Length == 0) TaskResult.Show(TaskLabel("Content.Conflict"));
            else TaskResult.Show(vm.Localization.Format("Todo.ConvertedToQuickCaptureCount",ids.Length),
                TaskLabel("Common.Open"), () => _ = OpenLinkedNoteAsync(ids[0]));
        }
        catch (Exception e) { TaskError(e); }
    }
}

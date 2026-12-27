using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

/// <summary>One picker for note menus, checklist proposals, and drops on a task list.</summary>
internal static class TaskLinkPicker
{
    internal static async Task ShowAsync(Grid host, WidgetManager manager, LocalizationService localization,
        QuickCaptureItem[] notes, Action<NoteLinkResult> confirmed, Action<string> notice,
        IReadOnlyList<NoteAction>? suggestions = null, Action<ChecklistReview>? reviewChanges = null,
        DateTimeOffset? initialDate = null)
    {
        if (notes.Length == 0 || !host.IsLoaded) return;
        string T(string key) => localization.T(key);
        bool single = notes.Length == 1;
        string fallback = T("QuickCapture.Untitled");
        var links = single ? await manager.RelatedTasksAsync(notes[0].Id) : ("", Array.Empty<TodoItem>());
        if (!host.IsLoaded) return;
        var candidates = suggestions ?? (single ? NoteActions.Propose(notes[0], fallback) : NoteActions.DefaultSelection(notes, fallback));
        var available = candidates.Where(choice => !links.Item2.Any(t => NoteActions.Matches(choice,t))).ToArray();
        var panel = new StackPanel { Spacing = 7, Width = 246 };
        var pop = new ContentChoicePanel(host, panel, T("QuickCapture.ConvertToTodo"), T("Common.Cancel"));
        var hint = new TextBlock
        {
            FontSize = 13, TextWrapping = TextWrapping.Wrap,
            Text = T(suggestions is null ? "Content.LinkPreview" : "Content.ReviewHint")
        };
        panel.Children.Add(hint);
        var existing = links.Item2;
        if (existing.Length != 0)
        {
            var linked = new ComboBox
            {
                ItemsSource = existing.Select(t => (object)((t.IsCompleted ? "✓ " : "") + t.Text)).ToArray(),
                SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                Header = localization.Format("Content.LinkedCount", existing.Length)
            };
            var open = new Button { Content = T("Content.OpenTask"), HorizontalAlignment = HorizontalAlignment.Stretch };
            open.Click += async (_, _) =>
            {
                if (linked.SelectedIndex < 0 || pop.Busy) return;
                var selected = existing[linked.SelectedIndex];
                pop.Hide();
                try { await manager.ShowTodoReminderTargetAsync(links.Item1, selected.Id, false); }
                catch (Exception error) { App.Log($"[TaskLinks] Could not open task hr=0x{error.HResult:X8}"); }
            };
            panel.Children.Add(linked);
            panel.Children.Add(open);
            var unlink = new Button { Content = T("Content.Unlink"), HorizontalAlignment = HorizontalAlignment.Stretch };
            unlink.Click += async (_, _) =>
            {
                if (linked.SelectedIndex < 0 || pop.Busy) return;
                pop.Busy = true;
                var selected = existing[linked.SelectedIndex];
                try
                {
                    bool removed = await manager.RemoveTaskLinkAsync(links.Item1, selected, notes[0].Id);
                    pop.Hide();
                    if (host.IsLoaded) notice(T(removed ? "Content.Unlinked" : "Content.Conflict"));
                }
                catch (Exception error)
                {
                    App.Log($"[TaskLinks] Unlink failed hr=0x{error.HResult:X8}");
                    pop.Busy = false;
                    hint.Text = T("Content.WriteFailed");
                }
            };
            panel.Children.Add(unlink);
            if (reviewChanges is not null && existing.Any(task => task.ChecklistSourceFingerprint is not null))
            {
                var review = ChecklistReview.Prepare(notes[0], existing);
                if (review.Conflict)
                    panel.Children.Add(new TextBlock { Text = T("Content.InlineChecklistCheck"), TextWrapping = TextWrapping.Wrap });
                else if (review.Edits.Count != 0)
                {
                    var button = new Button
                    {
                        Content = T("Content.InlineChecklist"), HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    button.Click += (_, _) =>
                    {
                        pop.Hide();
                        reviewChanges(review);
                    };
                    panel.Children.Add(button);
                }
            }
        }

        var choices = new ListView
        {
            ItemTemplate = (DataTemplate)Application.Current.Resources["DeskBoxChoiceTextTemplate"],
            SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 150,
            ItemsSource = available.Select((p,i) => (object)($"{i+1}. {p.Text}" +
                (suggestions is not null && p.Notes is not null ? "\n“" + p.Notes + "”" : ""))).ToArray(),
            Visibility = available.Length > 0 ? Visibility.Visible : Visibility.Collapsed
        };
        if (suggestions is null)
        {
            for (int i = 0; i < available.Length;)
            {
                if (available[i].Completed) { i++; continue; }
                int start = i++;
                while (i < available.Length && !available[i].Completed) i++;
                choices.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(i - start)));
            }
        }
        int selectIndex = panel.Children.Count;
        panel.Children.Add(choices);
        var grouped = new CheckBox { Content = T("Content.AsSteps"), IsChecked = false,
            Visibility = single && available.Length > 1 ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(grouped);
        var extra = new CheckBox { Content = T("Content.CreateExtra"), IsChecked = false,
            Visibility = single && existing.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(extra);
        string groupTitle = QuickCaptureTagParser.SplitForTodoConversion(notes[0], fallback).Title;
        var title = new TextBox { PlaceholderText = T("Todo.AddPlaceholder"), MaxLength = 2048 };
        panel.Children.Add(title);
        var date = new CalendarDatePicker
        {
            Date = initialDate, PlaceholderText = T("Todo.Filter.Undated"), HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(date);
        var files = new CheckBox { Content = T("Content.CopyFiles"),
            Visibility = notes.Any(n => n.Attachments.Count != 0) ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(files);

        var create = new Button { HorizontalAlignment = HorizontalAlignment.Stretch };
        var selectAll = new Button { Content = T("Content.SelectAll"), MinHeight = 24, FontSize = 12,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Padding = new Thickness(4,1,4,1) };
        selectAll.Click += (_,_) =>
        {
            if (choices.SelectedItems.Count == available.Length) choices.SelectedItems.Clear();
            else choices.SelectAll();
        };
        if (available.Length > 3) panel.Children.Insert(selectIndex, selectAll);
        NoteAction[] Selection() => choices.SelectedRanges.SelectMany(range =>
            available.Skip(range.FirstIndex).Take((int)range.Length)).ToArray();
        void Update()
        {
            if (pop.Busy) return;
            var selected = Selection();
            bool custom = extra.IsChecked == true;
            bool group = grouped.IsChecked == true && selected.Length > 1;
            int count = custom || group ? 1 : selected.Length;
            choices.IsEnabled = !custom;
            date.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            grouped.IsEnabled = !custom && selected.Length > 1;
            title.Visibility = count == 1 ? Visibility.Visible : Visibility.Collapsed;
            title.Text = custom ? "" : group ? groupTitle : selected.Length == 1 ? selected[0].Text : "";
            create.Content = localization.Format(manager.HasTodoDestination ? "Content.CreateTasks" : "Content.EnableTasks", count);
            create.IsEnabled = count > 0;
            create.Visibility = available.Length == 0 && !custom ? Visibility.Collapsed : Visibility.Visible;
        }
        choices.SelectionChanged += (_, _) => Update();
        grouped.Click += (_, _) => Update();
        extra.Click += (_, _) => Update();
        Update();
        create.Click += async (_, _) =>
        {
            if (!host.IsLoaded || pop.Busy || !create.IsEnabled) return;
            var selected = Selection();
            string name = title.Text.Trim();
            if (title.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(name))
            {
                title.Focus(FocusState.Programmatic);
                return;
            }
            if (extra.IsChecked == true)
                selected = [new(notes[0], name, NoteActions.Root(notes[0].Id) + "/extra/" + Guid.NewGuid().ToString("N"))];
            else if (grouped.IsChecked == true && selected.Length > 1)
                selected = [NoteActions.Group(selected, name)];
            else if (selected.Length == 1)
                selected[0] = selected[0] with { Text = name };
            if (selected.Length == 0) return;
            create.IsEnabled = false;
            pop.Busy = true;
            try
            {
                var batch = await manager.CreateTaskLinksAsync(selected, date.Date, files.IsChecked == true);
                pop.Hide();
                if (host.IsLoaded) confirmed(batch);
            }
            catch (Exception e)
            {
                App.Log($"[QuickCapture] Failed to create linked tasks hr=0x{e.HResult:X8}");
                hint.Text = T(e.Message switch
                {
                    "note.changed" => "Content.Conflict",
                    "todo.read_only" or "note.read_only" => "Content.ReadOnly",
                    _ => "Content.WriteFailed"
                });
                pop.Busy = false;
                create.IsEnabled = true;
            }
        };
        pop.Present(available.Length == 0 && existing.Length == 0 ? null : create);
    }
}

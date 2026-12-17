using DeskBox.Controls.Todo;
using DeskBox.Helpers;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private TodoTitleSchedule? _renameSchedule;
    private bool _applyingSchedule;

    private void DetailTitleCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        var session = ViewModel?.DetailSchedule;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isDisposed && session is not null && session == ViewModel?.DetailSchedule &&
                !ImeCompositionGuard.IsActivelyComposing(sender)) OnDetailTitleEdited();
        });
    }

    private void OnDetailTitleEdited()
    {
        if (_isDisposed || _applyingSchedule || ViewModel is not { DetailSchedule: { } session } vm ||
            !ReferenceEquals(DetailTitleTextBox.DataContext, session.Item)) return;
        vm.UpdateTitleSchedule(session, DetailTitleTextBox.Text);
        RefreshDetailSchedule();
        ScheduleDetailTitleAutoSave();
    }

    private void RefreshDetailSchedule()
    {
        if (_isDisposed || DetailDueDateSchedule is null || DetailScheduleSuggestion is null ||
            ViewModel is not { } vm) return;
        var session = vm.DetailSchedule;
        var draft = session is { Creating: true } ? session.Draft : null;

        void RefreshField(ScrollViewer slot, Button original, TodoSchedulePart part)
        {
            TodoSchedulePresenter.Update(slot, draft, vm.Localization, vm.SettingsService?.Settings.Todo, () =>
            {
                if (session != vm.DetailSchedule || _isDisposed) return;
                RefreshDetailSchedule();
                ScheduleDetailTitleAutoSave();
                DetailTitleTextBox.Focus(FocusState.Programmatic);
            }, part);
            original.Visibility = slot.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }
        RefreshField(DetailDueDateSchedule, DetailDueDateMetadataButton, TodoSchedulePart.Date);
        RefreshField(DetailReminderSchedule, DetailReminderMetadataButton, TodoSchedulePart.Reminder);
        RefreshField(DetailRecurrenceSchedule, DetailRecurrenceMetadataButton, TodoSchedulePart.Repeat);
        ShowSuggestion(DetailScheduleSuggestion, session, DetailTitleTextBox);
    }

    private bool NeedsDetailTimeChoice()
    {
        if (ViewModel?.DetailSchedule is not { IsUnresolved: true }) return false;
        TodoSchedulePresenter.FocusChoice(DetailDueDateSchedule);
        return true;
    }

    private void InlineTitleCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        var session = _renameSchedule;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (session is not null && session == _renameSchedule) RefreshRenameSchedule();
        });
    }

    private void InlineTitleChanged(object sender, TextChangedEventArgs args) => RefreshRenameSchedule();

    private void RefreshRenameSchedule()
    {
        if (_isDisposed || _applyingSchedule || ViewModel is not { } vm || _renameSchedule is not { } session ||
            TodoInlineEditor is null || ImeCompositionGuard.IsActivelyComposing(TodoEditTextBox)) return;
        vm.UpdateTitleSchedule(session, TodoEditTextBox.Text);
        ShowSuggestion(TodoInlineEditor.Accessory, session, TodoEditTextBox);
    }

    private void ShowSuggestion(ContentPresenter host, TodoTitleSchedule? session, TextBox editor)
    {
        if (session?.Suggestion is not { } suggestion || ViewModel is not { } vm)
        {
            host.Visibility = Visibility.Collapsed;
            host.Content = null;
            host.Tag = null;
            return;
        }

        bool IsCurrent() => !_isDisposed && ViewModel == vm && host.Tag is ScheduleHint active && active.Session == session &&
            (session == _renameSchedule || session == vm.DetailSchedule);
        if (host.Tag is not ScheduleHint hint || hint.Session != session)
        {
            hint = new ScheduleHint(session, vm.Localization.T("Todo.Schedule.Suggest"),
                vm.Localization.T("Todo.Schedule.Apply"), vm.Localization.T("Common.Cancel"));
            host.Content = hint.Panel;
            host.Tag = hint;
            hint.Dismiss.Click += (_, _) =>
            {
                if (!IsCurrent()) return;
                session.Dismiss();
                ShowSuggestion(host, session, editor);
                editor.Focus(FocusState.Programmatic);
            };
            hint.Apply.Click += async (_, _) =>
            {
                if (!IsCurrent() || _applyingSchedule) return;
                if (session.Suggestion?.CanSave != true)
                {
                    TodoSchedulePresenter.FocusChoice(hint.Time);
                    return;
                }

                _titleAutosaveTimer.Stop();
                await _titleSaveGate.WaitAsync();
                try
                {
                    if (!IsCurrent()) return;
                    _applyingSchedule = true;
                    var text = editor.Text;
                    if (!await vm.ApplyTitleSuggestionAsync(session, text) || _isDisposed ||
                        !ReferenceEquals(ViewModel, vm)) return;
                    if (_renameSchedule == session)
                    {
                        _renameSchedule = new TodoTitleSchedule(session.Item, creating: false);
                        if (editor.Text == text) TodoInlineEditor.Text = session.Item.Text;
                        ShowSuggestion(host, _renameSchedule, editor);
                    }
                    else if (!ReferenceEquals(vm.SelectedDetailItem, session.Item)) return;
                    RefreshDetailSchedule();
                    editor.Focus(FocusState.Programmatic);
                }
                catch (Exception ex)
                {
                    App.Log($"[Todo] Unable to apply title schedule: {ex.Message}");
                }
                finally
                {
                    _applyingSchedule = false;
                    _titleSaveGate.Release();
                }
            };
        }
        host.Visibility = Visibility.Visible;
        hint.Apply.IsEnabled = suggestion.CanSave;
        TodoSchedulePresenter.Update(hint.Time, session.Draft, vm.Localization, vm.SettingsService?.Settings.Todo,
            () =>
            {
                if (!IsCurrent()) return;
                ShowSuggestion(host, session, editor);
                editor.Focus(FocusState.Programmatic);
            }, TodoSchedulePart.Suggestion);
    }

    private sealed class ScheduleHint
    {
        internal TodoTitleSchedule Session { get; }
        internal Grid Panel { get; } = new() { ColumnSpacing = 5, Margin = new Thickness(0, 3, 0, 6) };
        internal ScrollViewer Time { get; } = new()
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Height = 28
        };
        internal Button Apply { get; } = new()
        {
            MinHeight = 0, MinWidth = 0, Height = 28, MaxWidth = 88, FontSize = 12,
            Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(7)
        };
        internal Button Dismiss { get; } = new()
        {
            MinHeight = 0, MinWidth = 0, Height = 28, Width = 24, Padding = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 }
        };

        internal ScheduleHint(TodoTitleSchedule session, string caption, string apply, string cancel)
        {
            Session = session;
            var label = new TextBlock
            {
                Text = caption, FontSize = 12, Opacity = 0.8, MaxWidth = 110,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            };
            Apply.Content = new TextBlock { Text = apply, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            Dismiss.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
            AutomationProperties.SetName(Apply, apply);
            AutomationProperties.SetName(Dismiss, cancel);
            ToolTipService.SetToolTip(Dismiss, cancel);
            ToolTipService.SetToolTip(label, caption);
            var controls = new FrameworkElement[] { label, Time, Apply, Dismiss };
            for (int i = 0; i < controls.Length; ++i)
            {
                Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1
                    ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                Grid.SetColumn(controls[i], i);
                Panel.Children.Add(controls[i]);
            }
            Panel.SizeChanged += (_, e) =>
                label.Visibility = e.NewSize.Width < 312 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}

using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    internal Flyout CreateTagPanel(WidgetItem[] selection)
    {
        var vm = ViewModel;
        string? folder = vm.CurrentFolderPath;
        // A focused name editor belongs to this panel, so the file view's
        // general "text editor active" guard must not block Save or Cancel.
        bool Current() => !_isDisposed && IsLoaded && !HasActiveInlineRename && !HasActiveOutboundDrag &&
            !_isImportBusy && !_isFolderNavigationOperationActive && ReferenceEquals(ViewModel, vm) &&
            FolderNavigationPathPolicy.ArePathsEqual(folder, vm.CurrentFolderPath);
        var panel = new WidgetQuickSettings(T(selection.Length == 0 ? "FileFilter.Manage" : "Tags.Title"),
            T("Widget.FolderNavigation.Up"), Current);
        var page = new StackPanel { Spacing = 8 };
        panel.Add(page);
        page.GotFocus += (_, e) => FlyoutTextInputActivation.ActivateVisibleBridges("FileTags", e.OriginalSource);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(hint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        panel.Add(hint);
        WidgetViewModel.TagTargets? target = null;
        string? saved = null;
        bool saving = false;
        var changes = new Dictionary<string, bool>();

        void Hint(string key)
        {
            hint.Text = T(key);
            hint.Visibility = Visibility.Visible;
        }

        void ClearPage()
        {
            hint.Visibility = Visibility.Collapsed;
            page.Children.Clear();
        }

        Button Command(string label, Action action, string? glyph = null)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = glyph is null ? new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } :
                    new FontIcon { Glyph = glyph, FontSize = 14 },
                MinWidth = 32, MinHeight = 32, Padding = new Thickness(7, 3, 7, 3)
            };
            if (glyph is not null)
            {
                button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
                ToolTipService.SetToolTip(button, label);
            }
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                if (button.IsLoaded && panel.IsActive && !saving) action();
            };
            return button;
        }

        bool Unchanged() => panel.IsActive &&
            vm.Config.Metadata.GetValueOrDefault(FileTagCatalog.MetadataKey) == saved;

        void Commit(Func<FileTagCatalog, bool> edit)
        {
            if (!Unchanged() || !vm.EditTags(edit)) { Hint("FileFilter.Invalid"); return; }
            ShowIndex();
        }

        async Task ApplyAsync(string? name = null, int color = 0, bool pin = true)
        {
            if (target is null || saving || TryBlockTransferMutation(selection)) return;
            if (!Unchanged()) { Hint("FileFilter.Changed"); return; }
            saving = true;
            page.IsHitTestVisible = false;
            try
            {
                bool ok = await vm.AssignTagsAsync(target, new Dictionary<string, bool>(changes),
                    name, color, Unchanged, pin);
                if (!panel.IsActive) return;
                if (!ok) { Hint("FileFilter.Changed"); return; }
                if (vm.IsFiltered) ResetSelectionForStackProjectionChange();
                panel.Flyout.Hide();
            }
            catch (Exception ex)
            {
                App.Log($"[FileTags] Save failed: {ex.GetType().Name}");
                Hint("FileFilter.Changed");
            }
            finally { saving = false; page.IsHitTestVisible = true; }
        }

        void ShowIndex()
        {
            ClearPage();
            saved = vm.Config.Metadata.GetValueOrDefault(FileTagCatalog.MetadataKey);
            if (FileTagCatalog.Decode(saved) is not { } book) { Hint("FileFilter.Changed"); return; }
            if (target is not null)
            {
                page.Children.Add(new TextBlock
                {
                    Text = _localizationService.Format("FileFilter.Selection", target.Files.Length),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            foreach (var tag in book.Tags)
            {
                var dot = new Border { Background = TagBrush(tag.Color), Width = 9, Height = 9, CornerRadius = new CornerRadius(5) };
                var label = new TextBlock { Text = tag.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
                ToolTipService.SetToolTip(label, tag.Name);
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Children = { dot, label } };
                if (target is not null)
                {
                    int assigned = target.Files.Count(item => tag.Members.Contains(item.Key));
                    bool? initial = assigned == 0 ? false : assigned == target.Files.Length ? true : null;
                    var box = new CheckBox
                    {
                        Content = content, IsThreeState = initial is null,
                        IsChecked = changes.TryGetValue(tag.Id, out bool use) ? use : initial
                    };
                    AutomationProperties.SetName(box, tag.Name);
                    box.Click += (_, _) =>
                    {
                        if (box.IsChecked is bool value) changes[tag.Id] = value;
                        else changes.Remove(tag.Id);
                    };
                    page.Children.Add(box);
                }
                else
                {
                    var edit = Command(tag.Name, () => Edit(tag));
                    if (tag.Pinned) content.Children.Add(new FontIcon { Glyph = "\uE718", FontSize = 11 });
                    edit.Content = content;
                    edit.HorizontalContentAlignment = HorizontalAlignment.Left;
                    edit.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
                    var up = Command(T("Widget.Stack.MoveUp"), () => Commit(db => db.Reorder(tag.Id, -1)), "\uE74A");
                    var down = Command(T("Widget.Stack.MoveDown"), () => Commit(db => db.Reorder(tag.Id, 1)), "\uE74B");
                    up.IsEnabled = book.Tags[0] != tag;
                    down.IsEnabled = book.Tags[^1] != tag;
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    Grid.SetColumn(up, 1);
                    Grid.SetColumn(down, 2);
                    row.Children.Add(edit);
                    row.Children.Add(up);
                    row.Children.Add(down);
                    page.Children.Add(row);
                }
            }
            page.Children.Add(Command(T("FileFilter.NewTag"), () => Edit(null)));
            if (target is not null && book.Tags.Count != 0)
                page.Children.Add(Command(T("Common.Save"), () => _ = ApplyAsync()));
            if (target is null)
                page.Children.Add(Command(T("FileFilter.ShowTags"), () =>
                {
                    panel.Flyout.Hide();
                    ChangeFilterMode(FileGrouping.Tags);
                }));
        }

        void Edit(FileTag? existing)
        {
            ClearPage();
            var name = new TextBox { Header = T("FileFilter.Name"), MaxLength = 32, Text = existing?.Name ?? "" };
            var pinned = new CheckBox { Content = T("FileFilter.Pin"), IsChecked = existing?.Pinned ?? true };
            var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var names = T("FileFilter.Colors").Split('|');
            int selected = existing?.Color ?? vm.Tags.Tags.Count % TagColors.Length;
            void SelectColor(int next)
            {
                selected = next;
                for (int i = 0; i < colors.Children.Count; i++)
                {
                    var b = (Button)colors.Children[i];
                    b.Content = new FontIcon
                    {
                        Glyph = i == selected ? "\uE73E" : "\uEA3B", FontSize = 16, Foreground = TagBrush(i)
                    };
                    AutomationProperties.SetItemStatus(b, i == selected ? T("FileFilter.Selected") : "");
                }
            }
            for (int i = 0; i < TagColors.Length; i++)
            {
                int slot = i;
                colors.Children.Add(Command(names[i], () => SelectColor(slot), "\uEA3B"));
            }
            SelectColor(selected);
            void Save()
            {
                string text = name.Text.Trim();
                if (text == T("FileFilter.All") || text == T("FileFilter.Untagged") ||
                    string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) ||
                    vm.Tags.Tags.Any(t => t.Id != existing?.Id && string.Equals(t.Name, text, StringComparison.OrdinalIgnoreCase)))
                {
                    Hint("FileFilter.Invalid");
                    return;
                }
                if (target is not null) _ = ApplyAsync(text, selected, pinned.IsChecked == true);
                else Commit(db => db.Save(existing?.Id, text, selected, pinned.IsChecked == true));
            }
            name.KeyDown += (_, args) =>
            {
                if (args.Key != Windows.System.VirtualKey.Enter || args.Handled || saving ||
                    ImeCompositionGuard.IsImeCompositionKeyEvent(args) || !panel.IsActive) return;
                args.Handled = true;
                Save();
            };
            page.Children.Add(name);
            page.Children.Add(colors);
            page.Children.Add(pinned);
            page.Children.Add(Command(T("Common.Save"), Save));
            page.Children.Add(Command(T("Common.Cancel"), ShowIndex));
            if (existing is not null)
                page.Children.Add(Command(T("Common.Delete"), () =>
                {
                    ClearPage();
                    page.Children.Add(new TextBlock
                    {
                        Text = _localizationService.Format("FileFilter.DeletePrompt", existing.Name),
                        TextWrapping = TextWrapping.Wrap
                    });
                    page.Children.Add(Command(T("Common.Delete"), () => Commit(db => db.Tags.RemoveAll(t => t.Id == existing.Id) == 1)));
                    page.Children.Add(Command(T("Common.Cancel"), ShowIndex));
                }));
            name.Loaded += (_, _) => name.Focus(FocusState.Programmatic);
        }

        panel.Flyout.Opened += async (_, _) =>
        {
            if (!panel.IsActive) return;
            if (selection.Length != 0)
            {
                Hint("FileFilter.Loading");
                try { target = await vm.CaptureTagTargetsAsync(selection); }
                catch (Exception ex) { App.Log($"[FileTags] Read failed: {ex.GetType().Name}"); }
                if (!panel.IsActive) return;
                if (target is null) { Hint("FileFilter.Changed"); return; }
            }
            ShowIndex();
        };
        return panel.Flyout;
    }
}

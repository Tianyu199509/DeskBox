using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

internal static class CaptureShortcutEditor
{
    internal static void AddTo(MenuFlyout menu, FrameworkElement anchor, WidgetKind kind, GlobalHotkeyService? service,
        Func<string,string> localize)
    {
        if (service is null) return;
        string label = service.CaptureKeyLabel(kind);
        ContentActionBar.Command(menu, localize("Content.Solo") + (label.Length > 0 ? " · " + label : ""),
            () => anchor.DispatcherQueue.TryEnqueue(() => Record(anchor,kind,service,localize)));
    }

    private static void Record(FrameworkElement anchor, WidgetKind kind, GlobalHotkeyService service, Func<string,string> t)
    {
        if (!anchor.IsLoaded) return;
        var hint = new TextBlock { Text = t("Content.AssignShortcut"), TextWrapping = TextWrapping.Wrap };
        var field = new TextBox { IsReadOnly = true, Text = service.CaptureKeyLabel(kind), PlaceholderText = "Ctrl + Shift + …" };
        var save = new Button { Content = t("Common.Save"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var panel = new StackPanel { Spacing = 6, Width = 225 };
        panel.Children.Add(hint);
        panel.Children.Add(field);
        panel.Children.Add(save);
        var flyout = new Flyout { Content = panel };
        GlobalHotkeyGesture? choice = null;
        field.PreviewKeyDown += (_,e) =>
        {
            if (e.Key is VirtualKey.Escape or VirtualKey.Tab) return;
            e.Handled = true;
            if (e.Key == VirtualKey.Back)
            {
                choice = null;
                field.Text = "";
                save.IsEnabled = true;
                return;
            }
            var mods = HotkeyModifierKeys.None;
            if (Win32Helper.IsKeyPressed(VirtualKey.Control)) mods |= HotkeyModifierKeys.Control;
            if (Win32Helper.IsKeyPressed(VirtualKey.Menu)) mods |= HotkeyModifierKeys.Alt;
            if (Win32Helper.IsKeyPressed(VirtualKey.Shift)) mods |= HotkeyModifierKeys.Shift;
            var candidate = new GlobalHotkeyGesture(mods,(int)e.Key);
            if (!GlobalHotkeyService.IsValidCaptureGesture(candidate)) return;
            field.Text = string.Join(" + ",new[]
            {
                mods.HasFlag(HotkeyModifierKeys.Control) ? "Ctrl" : "",
                mods.HasFlag(HotkeyModifierKeys.Alt) ? "Alt" : "",
                mods.HasFlag(HotkeyModifierKeys.Shift) ? "Shift" : "",
                e.Key is >= VirtualKey.Number0 and <= VirtualKey.Number9 ? ((int)e.Key - 48).ToString() : e.Key.ToString()
            }.Where(part => part.Length > 0));
            choice = candidate;
            save.IsEnabled = true;
        };
        save.Click += (_,_) =>
        {
            if (service.SetCaptureKey(kind,choice)) flyout.Hide();
            else hint.Text = t("Content.ShortcutBusy");
        };
        flyout.Opened += (_,_) =>
        {
            DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(anchor, "content-key");
            field.Focus(FocusState.Programmatic);
        };
        flyout.ShowAt(anchor);
    }
}

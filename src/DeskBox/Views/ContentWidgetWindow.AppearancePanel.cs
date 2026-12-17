using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private enum AppearancePage { Main, TitleIcon, Background }

    private Flyout BuildAppearancePanel(LocalizationService menuLocalization, WidgetManager? manager,
        AppearancePage start = AppearancePage.Main)
    {
        string T(string key) => menuLocalization.T(key);
        long generation = WindowInteractionGeneration;
        var member = _config;
        bool Current() => IsCurrentWindowInteraction(generation) && ReferenceEquals(member, _config);
        var panel = new WidgetQuickSettings(T("QuickSettings.Appearance"), T("Widget.FolderNavigation.Up"), Current);
        var flyout = panel.Flyout;

        // Only the system file picker needs to leave this flyout. Keep the
        // compact/group interaction alive until the returning page takes over.
        IDisposable? lease = null;
        Func<Task>? pending = null;
        void PickImage(Func<Task> pick, AppearancePage page)
        {
            if (pending is not null || !panel.IsActive) return;
            lease ??= AcquireCloseWidgetFlyoutHandoff();
            pending = async () =>
            {
                // Closed and the queued callback can each run after a group switch.
                if (!Current()) return;
                try { await pick(); }
                finally
                {
                    if (Current())
                        ShowFlyoutWithInteraction(BuildAppearancePanel(menuLocalization, manager, page), ContentWidgetShell);
                }
            };
            flyout.Hide();
        }
        flyout.Closed += (_, _) =>
        {
            if (pending is not null && Current()) QueueInteractionGuardedFlyout(lease, pending);
            else lease?.Dispose();
            pending = null;
            lease = null;
        };

        WidgetChromeMenuBuilder.Create(panel, _config, _descriptor, menuLocalization, manager, SetChromeModeOverride);
        WidgetBorderMenuBuilder.Create(panel, menuLocalization, _config, SetWidgetBorderModeOverride);

        ComboBox? colorField = null;
        FrameworkElement ColorEditor() => BuildWidgetForegroundColorPicker(panel);
        colorField = WidgetForegroundMenuBuilder.Create(panel, _config, menuLocalization, SetWidgetForegroundModeOverride, () =>
        {
            // Let the ComboBox dismiss its own popup before swapping the page.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (panel.IsActive)
                    panel.ShowDetail(colorField!, ColorEditor());
            });
        });
        panel.AddPage(T("Widget.Foreground.CustomColor").TrimEnd('…', '.'), "\uE790",
            ColorEditor, () => WidgetForegroundSettings.GetModeOverride(_config) == WidgetForegroundSettings.ModeCustom);

        if (_config.WidgetKind == WidgetKind.Glance && CurrentContent is GlanceWidgetContentAdapter glance)
        {
            bool UsesImageColor() =>
                (glance.ViewModel.TextColorMode == GlanceTextColorMode.Adaptive &&
                 !glance.ViewModel.HasExplicitWidgetForeground && glance.ViewModel.HasVisibleCurrentImage &&
                 !WidgetBackgroundCustomization.HasCustomBackground(_config)) ||
                glance.ViewModel.TextColorMode is GlanceTextColorMode.Light or GlanceTextColorMode.Dark;

            panel.Add(new TextBlock
            {
                Text = T("Widget.Foreground.GlanceAdaptiveActive"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12
            }, UsesImageColor);
            Button follow = null!;
            follow = panel.AddLink(T("Widget.Foreground.SwitchGlanceToFollowWidget"), "\uE8A7",
                () => _ = FollowWidgetAsync(), drillIn: false, visible: UsesImageColor);
            async Task FollowWidgetAsync()
            {
                follow.IsEnabled = false;
                try { await glance.ViewModel.SetTextColorModeAsync(GlanceTextColorMode.FollowWidget); }
                catch (Exception ex) { App.Log($"[WidgetForeground] Follow widget failed: {ex}"); }
                finally { follow.IsEnabled = true; panel.Refresh(); }
            }
        }

        panel.AddSeparator();
        FrameworkElement IconEditor() => BuildTitleIconCustomizer(flyout,
            () => PickImage(RunTitleIconImagePickAsync, AppearancePage.TitleIcon));
        FrameworkElement BackgroundEditor() => BuildWidgetBackgroundCustomizer(flyout,
            () => PickImage(RunWidgetBackgroundImagePickAsync, AppearancePage.Background));
        var icon = panel.AddPage(T("QuickSettings.TitleIcon"), "\uECA5", IconEditor);
        panel.AddPage(T("Settings.Caption.Title"), "\uE8D2", () => BuildTitleStylePage(menuLocalization, panel));
        var background = panel.AddPage(T("QuickSettings.Background"), "\uEB9F", BackgroundEditor);
        if (start == AppearancePage.TitleIcon) panel.ShowDetail(icon, IconEditor());
        if (start == AppearancePage.Background) panel.ShowDetail(background, BackgroundEditor());
        return flyout;
    }
}

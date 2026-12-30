using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

internal static class FileOpenWithMenuBuilder
{
    internal static OpenWithMenuPayload? Build(WidgetItem item, FrameworkElement root, string chooseLabel,
        Func<Task> chooseAsync, Action onFailure, CancellationToken cancellationToken = default,
        Func<bool>? canInvoke = null)
    {
        if (item.IsFolder ||
            !ShellOpenWithHelper.SupportsOpenWith(item.Path))
        {
            return null;
        }

        IReadOnlyList<CachedOpenWithAppDescriptor> apps;
        try
        {
            // A specific handler would execute in a local STA or its
            // asInvoker proxy. Keep the shell picker available instead.
            apps = IsolatedShellLaunch.RequiresDesktop()
                ? []
                : ShellOpenWithHelper.GetRecommendedAppDescriptors(item.Path);
        }
        catch
        {
            apps = [];
        }

        var items = new List<MenuFlyoutItemBase>();
        var iconPairs = new List<(MenuFlyoutItem Row, CachedOpenWithAppDescriptor App)>();
        foreach (CachedOpenWithAppDescriptor app in apps)
        {
            string capturedAssocName = app.AssocName;
            string capturedUiName = app.UiName;
            var appItem = new MenuFlyoutItem
            {
                Text = capturedUiName,
                Icon = new FontIcon { Glyph = "\uECAA" }
            };
            iconPairs.Add((appItem, app));
            appItem.Click += async (_, _) =>
            {
                if (canInvoke?.Invoke() == false) return;
                string path = item.Path;
                if (!await ShellLaunchService.TryInvokeRecommendedAppAsync(path, capturedAssocName, capturedUiName))
                {
                    onFailure();
                }
            };
            items.Add(appItem);
        }

        if (apps.Count > 0)
        {
            items.Add(new MenuFlyoutSeparator());
        }

        var chooseApp = new MenuFlyoutItem
        {
            Text = chooseLabel,
            Icon = new FontIcon { Glyph = "\uE8A9" }
        };
        chooseApp.Click += (_, _) => UiDispatch.PostAfterCallback(chooseAsync);
        items.Add(chooseApp);

        // Reserve the icon column before the submenu opens. Some handlers only
        // publish an executable name. A slow/broken handler must not stall others.
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var dispatcher = root.DispatcherQueue;
        int size = (int)Math.Clamp(Math.Round(20 * (root.XamlRoot?.RasterizationScale ?? 1)), 20, 48);
        _ = Parallel.ForEachAsync(iconPairs, new ParallelOptions { MaxDegreeOfParallelism = 3 },
            async (pair, _) =>
            {
                try
                {
                    if (lifetime.IsCancellationRequested) return;
                    var bytes = await ShellOpenWithHelper.ResolveDescriptorIconPngBytesAsync(pair.App, size)
                        .ConfigureAwait(false);
                    if (bytes is null || lifetime.IsCancellationRequested) return;
                    var image = await IconHelper.CreateBitmapImageAsync(dispatcher, bytes, size).ConfigureAwait(false);
                    if (image is null || lifetime.IsCancellationRequested) return;
                    dispatcher.TryEnqueue(() =>
                    {
                        if (!lifetime.IsCancellationRequested)
                            pair.Row.Icon = new ImageIcon { Source = image };
                    });
                }
                catch (Exception ex) { App.Log($"[OpenWith] Icon unavailable: {ex.Message}"); }
            });

        return new OpenWithMenuPayload(items, () =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        });
    }
}

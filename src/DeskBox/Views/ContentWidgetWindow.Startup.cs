using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    // Only a visible standalone file widget can enter this path. Fast folders
    // still present once with complete content. For a slow folder the shell
    // shows its final title and bounds, with no actionable stale file entries.
    internal async Task<bool> TryPresentPendingStartupShellAsync(CancellationToken cancellationToken)
    {
        if (ContentReadyTask.IsCompleted) return false;
        await Task.WhenAny(ContentReadyTask, Task.Delay(150, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (ContentReadyTask.IsCompleted || App.IsShuttingDown || IsClosing || Visible ||
            !_config.IsVisible || _config.IsCollapsed) return false;

        var progress = new ProgressBar
        {
            IsIndeterminate = true,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(24, 0, 24, 0),
            IsHitTestVisible = false
        };
        bool hitTest = RootGrid.IsHitTestVisible;
        RootGrid.Children.Add(progress);
        try
        {
            RootGrid.IsHitTestVisible = false;
            PrepareTrayShowAnimationForCurrentTopology();
            ShowPreparedAtDesktopLayer(persistVisibility: false);
            CompleteTrayShowWithoutAnimation();
            await ContentReadyTask.WaitAsync(cancellationToken);
            return true;
        }
        finally
        {
            if (!IsClosing)
            {
                progress.IsIndeterminate = false;
                RootGrid.Children.Remove(progress);
                RootGrid.IsHitTestVisible = hitTest;
            }
        }
    }
}

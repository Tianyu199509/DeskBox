using DeskBox.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private Action? _fastForwardActiveContentTransition;

    // During a switch the outgoing presenter is intentionally opaque.
    // Its frame cannot establish readiness of the new member.
    internal bool IsIncomingContentReady(IWidgetContent incoming) =>
        ReferenceEquals(_hostedContent, incoming) &&
        ShellContent is FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } view &&
        ReferenceEquals(ShellContentPresenter.Content, view) &&
        ShellContentPresenter.Visibility == Visibility.Visible &&
        ReferenceEquals(view.XamlRoot, XamlRoot);

    internal void FastForwardActiveContentTransition() =>
        _fastForwardActiveContentTransition?.Invoke();

    private Task RunContentTransitionStoryboardAsync(
        Storyboard storyboard,
        TimeSpan completionFallbackDelay,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackCts = new CancellationTokenSource();
        EventHandler<object>? storyboardCompleted = null;
        bool settled = false;

        void Settle(bool cancelled)
        {
            if (settled)
            {
                return;
            }

            settled = true;
            _fastForwardActiveContentTransition = null;
            try
            {
                fallbackCts.Cancel();
                fallbackCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            if (storyboardCompleted is not null)
            {
                storyboard.Completed -= storyboardCompleted;
            }

            storyboard.Stop();
            storyboard.Children.Clear();
            SetContentTransitionVisuals(incomingVisible: !cancelled);
            if (cancelled)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            else
            {
                completion.TrySetResult();
            }
        }

        async Task RunCompletionFallbackAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(completionFallbackDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() => Settle(cancelled: false));
        }

        storyboardCompleted = (_, _) => Settle(cancelled: false);
        storyboard.Completed += storyboardCompleted;
        _fastForwardActiveContentTransition = () =>
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                Settle(cancelled: false);
            }
            else
            {
                DispatcherQueue.TryEnqueue(() => Settle(cancelled: false));
            }
        };
        CancellationTokenRegistration registration = cancellationToken.Register(
            () => DispatcherQueue.TryEnqueue(() => Settle(cancelled: true)));
        _ = completion.Task.ContinueWith(
            _ => registration.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        storyboard.Begin();
        _ = RunCompletionFallbackAsync(fallbackCts.Token);
        return completion.Task;
    }
}

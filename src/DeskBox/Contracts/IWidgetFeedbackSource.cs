using DeskBox.Models;

namespace DeskBox.Contracts;

public sealed class WidgetFeedbackRequestedEventArgs(
    WidgetFeedbackRequest request) : EventArgs
{
    public WidgetFeedbackRequest Request { get; } = request;
    internal bool PresentedInline { get; init; }
    internal bool IsDismissal { get; private init; }

    // Withdraw just the keyed message. A newer warning or undo action may
    // already occupy the same presenter when a write finally succeeds.
    internal WidgetFeedbackRequestedEventArgs Dismiss()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Request.DeduplicationKey);
        return new(Request) { IsDismissal = true };
    }
}

public interface IWidgetFeedbackSource
{
    event EventHandler<WidgetFeedbackRequestedEventArgs>? FeedbackRequested;
}

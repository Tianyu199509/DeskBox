using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Controls.WidgetContents;

internal static class TodoNoteImportFeedback
{
    // An intentional copy is a separate, one-shot action. In particular it
    // must never be installed as Quick Capture's Ctrl+Z callback.
    internal static void OfferCopy(
        TodoNoteImportResult result, LocalizationService localization,
        Func<Task<TodoNoteImportResult>> repeat, Action<WidgetFeedbackRequestedEventArgs> notify)
    {
        const string key = "todo-note-repeat";
        int invoked = 0;
        string message = localization.Format("QuickCapture.AlreadyConverted", result.Skipped.Count);
        if (result.Created > 0)
            message = localization.Format("QuickCapture.ConvertedToTodoCount", result.Created) + " · " + message;

        notify(new(new WidgetFeedbackRequest(message, WidgetFeedbackSeverity.Info, key,
            localization.T("QuickCapture.ConvertAgain"), RepeatAsync)));

        async Task RepeatAsync()
        {
            if (Interlocked.Exchange(ref invoked, 1) != 0) return;
            try
            {
                var copied = await repeat();
                if (copied.Created > 0)
                {
                    notify(new(new WidgetFeedbackRequest(
                        localization.Format("QuickCapture.ConvertedToTodoCount", copied.Created),
                        WidgetFeedbackSeverity.Success, key)));
                    return;
                }
            }
            catch (Exception error)
            {
                App.Log($"[Todo] Could not repeat note conversion hr=0x{error.HResult:X8}");
            }
            notify(new(new WidgetFeedbackRequest(localization.T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error, key)));
        }
    }
}

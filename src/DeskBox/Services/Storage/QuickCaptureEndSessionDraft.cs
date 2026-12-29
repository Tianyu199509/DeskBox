using DeskBox.Models;

namespace DeskBox.Services;

// Windows can terminate us as soon as WM_ENDSESSION returns. Read controls
// once on the window thread, then use only the normal store and immutable
// values. Waiting on the editor or refreshing its list would need the same
// dispatcher that is still handling the message.
internal sealed record QuickCaptureEndSessionDraft(
    string Body,
    QuickCaptureAppearancePreset Appearance,
    TextContentFormat Format,
    DroppedFilePath[] Files,
    bool Pin = false,
    bool CopyLinked = false,
    string? ItemId = null,
    string? Title = null,
    string? ExpectedBody = null,
    QuickCaptureDraftCommit.Request? Creation = null,
    bool RecoveryOnly = false)
{
    internal Task PersistAsync(QuickCaptureService store, Task? alreadySubmitting = null,
        string? recoveryDirectory = null) => Task.Run(async () =>
    {
        // A live editor can own the dispatcher continuation needed to finish
        // an earlier submission. Do not wait for it or re-import its files.
        bool busy = alreadySubmitting is { IsCompleted: false } || Creation is { Owner.IsWriting: true };
        Task<bool> write = RecoveryOnly || busy || Creation is { Owner.LastWriteFailed: true }
            ? Task.FromResult(false) : TryWriteAsync(store, alreadySubmitting);
        try
        {
            // Leave part of the shared three-second budget for local recovery.
            if (await write.WaitAsync(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false)) return;
        }
        catch (TimeoutException) { }

        try
        {
            await QuickJotRecovery.PreserveAsync(recoveryDirectory ?? DeskBoxDataPathService.Current.RecoveryDirectory,
                Body, Format, Files, releaseAfterCopy: !busy && alreadySubmitting is null && write.IsCompleted).ConfigureAwait(false);
            App.Log("[QuickCapture] Preserved an unconfirmed end-session write in local recovery.");
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapture] End-session recovery failed hr=0x{ex.HResult:X8}. Kept staged files.");
        }
    });

    private async Task<bool> TryWriteAsync(QuickCaptureService store, Task? alreadySubmitting)
    {
        try
        {
            if (alreadySubmitting is Task<QuickCaptureWriteResult> inline)
            {
                var result = await inline.ConfigureAwait(false);
                return result is { Saved: true, WasTruncated: false, Item: not null } &&
                    (string.IsNullOrWhiteSpace(Body) || result.Item.Body == Body);
            }
            if (alreadySubmitting is not null)
            {
                await alreadySubmitting.ConfigureAwait(false);
                return true;
            }
            if (Body.Length > QuickCaptureService.MaxItemBodyCharacters) return false;

            Task<QuickCaptureWriteResult> Create() =>
                store.AddComposedItemAsync(Title, Body, Appearance, Format, Pin, Files, CopyLinked);
            Task<QuickCaptureWriteResult> Update(string id, string? title, string? expected) =>
                store.UpdateItemDetailsWithResultAsync(id, title, Body, Appearance, Format, expected);

            var saved = Creation is { } request
                ? await request.Owner.SaveAsync(request, Body, Appearance, Format, Create,
                    item => Update(item.Id, item.Title, item.Body)).ConfigureAwait(false)
                : ItemId is { } id ? await Update(id, Title, ExpectedBody).ConfigureAwait(false)
                : await Create().ConfigureAwait(false);

            if (saved.Conflict && ItemId is not null)
                saved = await store.AddDetailedItemWithResultAsync(Title, Body, Appearance, Format).ConfigureAwait(false);
            if (!saved.Saved || saved.Item is null || saved.WasTruncated) return false;
            QuickCapturePaste.Release(Files);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapture] End-session write failed hr=0x{ex.HResult:X8}");
            return false;
        }
    }
}

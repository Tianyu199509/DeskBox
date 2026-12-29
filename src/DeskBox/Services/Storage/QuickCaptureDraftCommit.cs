using DeskBox.Models;

namespace DeskBox.Services;

// A live editor, its hibernating handoff and a rematerialized editor can all
// hold the same unsaved draft. They share one creation receipt. Later text
// changes use an optimistic edit, never another import of the same files.
internal sealed class QuickCaptureDraftCommit
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _revision;
    private long _savedRevision;
    private QuickCaptureWriteResult? _saved;
    private (string Body, QuickCaptureAppearancePreset Appearance, TextContentFormat Format) _source;

    internal bool IsWriting => _gate.CurrentCount == 0;
    internal bool HasClaim => IsWriting || _saved is not null;
    internal bool LastWriteFailed { get; private set; }
    internal bool HasReceipt => _saved is not null;
    internal bool Acknowledges(string body) =>
        !IsWriting && !LastWriteFailed && _saved is { WasTruncated: false } && _source.Body == body;
    internal readonly record struct Request(QuickCaptureDraftCommit Owner, long Revision)
    {
        internal bool IsCurrent => Revision == Volatile.Read(ref Owner._revision);
    }
    internal Request Capture() => new(this, Interlocked.Increment(ref _revision));

    internal async Task<QuickCaptureWriteResult> SaveAsync(
        Request request, string body, QuickCaptureAppearancePreset appearance, TextContentFormat format,
        Func<Task<QuickCaptureWriteResult>> create, Func<QuickCaptureItem, Task<QuickCaptureWriteResult>> update)
    {
        if (request.Owner != this) throw new InvalidOperationException("Draft owner changed.");
        await _gate.WaitAsync();
        try
        {
            var source = (body, appearance, format);
            if (_saved is not null && (request.Revision <= _savedRevision || source == _source))
            {
                if (request.Revision >= _savedRevision) LastWriteFailed = false;
                _savedRevision = Math.Max(request.Revision, _savedRevision);
                return _saved;
            }

            var result = _saved?.Item is { } item ? await update(item) : await create();
            if (result.Saved && result.Item is not null)
            {
                _saved = result;
                _source = source;
                _savedRevision = request.Revision;
                LastWriteFailed = false;
            }
            else LastWriteFailed = true;
            return result;
        }
        catch
        {
            LastWriteFailed = true;
            throw;
        }
        finally { _gate.Release(); }
    }
}

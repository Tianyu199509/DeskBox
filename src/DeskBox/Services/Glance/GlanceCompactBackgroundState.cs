namespace DeskBox.Services;

internal readonly record struct GlanceCompactBackgroundRequest(
    int Token,
    string Path,
    int DecodePixelWidth,
    bool IsInitialImmediateLoad,
    long LastWriteTicks = 0)
{
    internal bool Matches(string path, int width, long lastWriteTicks) =>
        DecodePixelWidth == width && LastWriteTicks == lastWriteTicks &&
        string.Equals(path, Path, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Double-buffered state machine for the Glance compact (capsule) full-bleed
/// background image.
///
/// On the first collapse load (when no decoded frame is active yet), the newly
/// created bitmap is returned immediately so the capsule enters full-bleed mode
/// without an extra layout pass. On subsequent image or decode-width switches,
/// the previous decoded bitmap stays active while the replacement streams in;
/// only when the replacement opens is it promoted to active, preventing the
/// capsule from flashing blank mid-decode.
/// </summary>
internal sealed class GlanceCompactBackgroundState
{
    private int _token;
    private GlanceCompactBackgroundRequest? _active;
    private GlanceCompactBackgroundRequest? _pending;
    private GlanceCompactBackgroundRequest? _failed;
    private object? _pendingImage;

    public object? ActiveImage { get; private set; }
    public string? ActivePath => _active?.Path;
    public int ActiveDecodeWidth => _active?.DecodePixelWidth ?? 0;
    public bool HasPending => _pendingImage is not null;

    public GlanceCompactBackgroundRequest? BeginRequest(string? path, int decodePixelWidth, long lastWriteTicks = 0)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Clear();
            return null;
        }

        // Clock ticks cannot keep retrying the same broken bytes. A new
        // file revision, size or visible lifetime permits another decode.
        if (_failed?.Matches(path, decodePixelWidth, lastWriteTicks) == true)
        {
            CancelPending();
            return null;
        }
        _failed = null;
        if (_active?.Matches(path, decodePixelWidth, lastWriteTicks) == true)
        {
            CancelPending();
            return null;
        }
        if (_pending?.Matches(path, decodePixelWidth, lastWriteTicks) == true) return null;
        CancelPending();
        return new(++_token, path, decodePixelWidth, ActiveImage is null, lastWriteTicks);
    }

    public void AttachStartedLoad(GlanceCompactBackgroundRequest request, object image)
    {
        if (request.Token != _token)
        {
            return;
        }

        if (request.IsInitialImmediateLoad)
        {
            ActiveImage = image;
            _active = request;
            return;
        }

        _pendingImage = image;
        _pending = request;
    }

    public bool TryCompletePending(int token)
    {
        if (token != _token || _pendingImage is null)
        {
            return false;
        }

        ActiveImage = _pendingImage;
        _active = _pending;
        _pendingImage = null;
        _pending = null;
        return true;
    }

    public bool OnFailed(int token)
    {
        if (_pending?.Token == token)
        {
            _failed = _pending;
            CancelPending();
            return false;
        }

        if (_active is not { IsInitialImmediateLoad: true } first || first.Token != token) return false;
        _failed = first;
        ActiveImage = null;
        _active = null;
        return true;
    }

    public void Clear()
    {
        _token++;
        ActiveImage = null;
        _active = _pending = _failed = null;
        _pendingImage = null;
    }

    private void CancelPending()
    {
        if (_pending is null) return;

        _token++;
        _pendingImage = null;
        _pending = null;
    }
}

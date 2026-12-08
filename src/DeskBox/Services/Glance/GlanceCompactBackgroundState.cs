namespace DeskBox.Services;

internal readonly record struct GlanceCompactBackgroundRequest(
    int Token,
    string Path,
    int DecodePixelWidth,
    bool IsInitialImmediateLoad);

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
    private object? _activeImage;
    private string? _activePath;
    private int _activeDecodeWidth;
    private object? _pendingImage;
    private string? _pendingPath;
    private int _pendingDecodeWidth;

    public object? ActiveImage => _activeImage;
    public string? ActivePath => _activePath;
    public int ActiveDecodeWidth => _activeDecodeWidth;
    public bool HasPending => _pendingImage is not null;

    public GlanceCompactBackgroundRequest? BeginRequest(string? path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Clear();
            return null;
        }

        if (_activeImage is not null &&
            IsSamePath(_activePath, path) &&
            _activeDecodeWidth == decodePixelWidth)
        {
            CancelPending();
            return null;
        }

        if (_pendingImage is not null &&
            IsSamePath(_pendingPath, path) &&
            _pendingDecodeWidth == decodePixelWidth)
        {
            return null;
        }

        int token = ++_token;
        bool isInitial = _activeImage is null;
        return new GlanceCompactBackgroundRequest(token, path, decodePixelWidth, isInitial);
    }

    public void AttachStartedLoad(GlanceCompactBackgroundRequest request, object image)
    {
        if (request.Token != _token)
        {
            return;
        }

        if (request.IsInitialImmediateLoad)
        {
            _activeImage = image;
            _activePath = request.Path;
            _activeDecodeWidth = request.DecodePixelWidth;
            _pendingImage = null;
            _pendingPath = null;
            _pendingDecodeWidth = 0;
            return;
        }

        _pendingImage = image;
        _pendingPath = request.Path;
        _pendingDecodeWidth = request.DecodePixelWidth;
    }

    public bool TryCompletePending(int token)
    {
        if (token != _token || _pendingImage is null)
        {
            return false;
        }

        _activeImage = _pendingImage;
        _activePath = _pendingPath;
        _activeDecodeWidth = _pendingDecodeWidth;
        _pendingImage = null;
        _pendingPath = null;
        _pendingDecodeWidth = 0;
        return true;
    }

    public void OnFailed(int token)
    {
        if (token != _token)
        {
            return;
        }

        _pendingImage = null;
        _pendingPath = null;
        _pendingDecodeWidth = 0;
    }

    public void Clear()
    {
        _token++;
        _activeImage = null;
        _activePath = null;
        _activeDecodeWidth = 0;
        _pendingImage = null;
        _pendingPath = null;
        _pendingDecodeWidth = 0;
    }

    private void CancelPending()
    {
        if (_pendingImage is null && _pendingPath is null)
        {
            return;
        }

        _token++;
        _pendingImage = null;
        _pendingPath = null;
        _pendingDecodeWidth = 0;
    }

    private static bool IsSamePath(string? left, string? right) =>
        left is not null &&
        right is not null &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

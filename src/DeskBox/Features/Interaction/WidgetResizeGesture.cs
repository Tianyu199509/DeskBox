using Windows.Graphics;

namespace DeskBox.Services;

internal sealed class WidgetResizeGesture
{
    public bool IsActive { get; private set; }
    private bool _finishing;

    public bool TryStart(Func<bool> capture)
    {
        if (IsActive || _finishing || !capture())
        {
            return false;
        }

        IsActive = true;
        return true;
    }

    // The last coalesced frame still needs the active resize constraints.
    // Capture loss can reenter both during that frame and during release.
    public void Finish(Func<RectInt32> finalFrame, Action<RectInt32> persist, Action cleanup)
    {
        if (!IsActive || _finishing)
        {
            return;
        }

        _finishing = true;
        try
        {
            RectInt32 bounds = finalFrame();
            IsActive = false;
            persist(bounds);
        }
        finally
        {
            IsActive = false;
            try
            {
                cleanup();
            }
            finally
            {
                _finishing = false;
            }
        }
    }
}

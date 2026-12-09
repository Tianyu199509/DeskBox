namespace DeskBox.Services.Display;

/// <summary>
/// One monitor's current mode versus the user's persisted (registry) mode,
/// both in physical pixels as reported by <c>EnumDisplaySettings</c>.
/// </summary>
internal readonly record struct DisplayModeSample(
    string DeviceName,
    int CurrentWidth,
    int CurrentHeight,
    int RegistryWidth,
    int RegistryHeight);

/// <summary>
/// Detects temporary display-mode downgrades applied by exclusive fullscreen
/// apps (<c>ChangeDisplaySettings(CDS_FULLSCREEN)</c>): the current mode is
/// smaller than the mode persisted in the registry. A real user resolution
/// change updates the registry too, so it never reads as transient — no
/// separately stored "native resolution" is needed.
/// </summary>
internal static class TransientDisplayModePolicy
{
    internal static bool IsTransientDowngrade(DisplayModeSample sample)
    {
        if (sample.CurrentWidth <= 0 ||
            sample.CurrentHeight <= 0 ||
            sample.RegistryWidth <= 0 ||
            sample.RegistryHeight <= 0)
        {
            return false;
        }

        if (sample.CurrentWidth == sample.RegistryWidth &&
            sample.CurrentHeight == sample.RegistryHeight)
        {
            return false;
        }

        // Pure orientation swap (portrait/landscape) is not a downgrade.
        if (sample.CurrentWidth == sample.RegistryHeight &&
            sample.CurrentHeight == sample.RegistryWidth)
        {
            return false;
        }

        long currentArea = (long)sample.CurrentWidth * sample.CurrentHeight;
        long registryArea = (long)sample.RegistryWidth * sample.RegistryHeight;
        return currentArea < registryArea;
    }

    internal static bool HasTransientDowngrade(IReadOnlyList<DisplayModeSample>? samples)
    {
        if (samples is null)
        {
            return false;
        }

        for (int i = 0; i < samples.Count; i++)
        {
            if (IsTransientDowngrade(samples[i]))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Time-bounded hold for the display-topology gate while a transient mode
/// downgrade is active. Holding parks topology restores so widgets are not
/// re-laid-out (and their physical position cache is not rewritten) against
/// a game's temporary low resolution; the parked restore runs once the
/// original mode returns.
/// <para>
/// While a fullscreen app is detected the hold is unconditional. Without a
/// fullscreen signal it lasts at most <see cref="UnattendedHoldLimit"/> after
/// the downgrade (or the last fullscreen observation), so a stale registry
/// mode can never park restores indefinitely.
/// </para>
/// </summary>
internal sealed class TransientDisplayModeHold
{
    internal static readonly TimeSpan DefaultUnattendedHoldLimit = TimeSpan.FromSeconds(90);

    private readonly Func<DateTimeOffset> _clock;
    private DateTimeOffset? _anchor;

    public TransientDisplayModeHold(
        Func<DateTimeOffset>? clock = null,
        TimeSpan? unattendedHoldLimit = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        UnattendedHoldLimit = unattendedHoldLimit ?? DefaultUnattendedHoldLimit;
    }

    public TimeSpan UnattendedHoldLimit { get; }

    public bool IsHolding { get; private set; }

    public bool Observe(bool hasTransientDowngrade, bool isFullscreenActive)
    {
        if (!hasTransientDowngrade)
        {
            _anchor = null;
            IsHolding = false;
            return false;
        }

        DateTimeOffset now = _clock();
        if (_anchor is null || isFullscreenActive)
        {
            _anchor = now;
        }

        IsHolding = now - _anchor.Value < UnattendedHoldLimit;
        return IsHolding;
    }
}

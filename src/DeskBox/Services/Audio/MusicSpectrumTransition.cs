namespace DeskBox.Services.Audio;

/// <summary>
/// Crossfade successive inputs from the last displayed bands. Once a transition
/// finishes, normal FFT frames pass through without any extra smoothing or lag.
/// </summary>
internal sealed class MusicSpectrumTransition
{
    internal const float BlendSeconds = 0.32f;
    internal const float SettleSeconds = 0.50f;
    private readonly float[] _from = new float[MusicSpectrumFft.BandCount];
    private float _elapsed;
    private float _startOpacity = 1f;

    public float Opacity { get; private set; } = 1f;

    public void BeginBlend(ReadOnlySpan<float> displayed)
    {
        displayed.CopyTo(_from);
        _startOpacity = Opacity;
        _elapsed = 0f;
    }

    public void Blend(Span<float> bands, float dt)
    {
        if (_elapsed >= BlendSeconds) return;
        _elapsed = Math.Min(BlendSeconds, _elapsed + dt);
        float weight = SmoothStep(_elapsed / BlendSeconds);
        Opacity = float.Lerp(_startOpacity, 1f, weight);
        for (int i = 0; i < bands.Length; i++)
        {
            bands[i] = float.Lerp(_from[i], bands[i], weight);
        }
    }

    public void BeginSettle()
    {
        _startOpacity = Opacity;
        _elapsed = 0f;
    }

    // Advance each visual from its current value using the remaining fraction of
    // the same curve. This also works when a resize resamples the silk anchors.
    public float AdvanceSettle(Span<float> displayed, float dt, bool fadeOut)
    {
        float previous = SmoothStep(_elapsed / SettleSeconds);
        _elapsed = Math.Min(SettleSeconds, _elapsed + dt);
        float next = SmoothStep(_elapsed / SettleSeconds);
        float rate = next >= 1f ? 1f : (next - previous) / (1f - previous);
        Opacity = float.Lerp(_startOpacity, fadeOut ? 0f : 1f, next);
        for (int i = 0; i < displayed.Length; i++)
        {
            displayed[i] *= 1f - rate;
        }

        return rate;
    }

    public void Reset()
    {
        _elapsed = SettleSeconds;
        Opacity = _startOpacity = 1f;
    }

    private static float SmoothStep(float t) => t * t * (3f - 2f * t);
}

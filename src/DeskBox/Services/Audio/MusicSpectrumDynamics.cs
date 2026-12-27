namespace DeskBox.Services.Audio;

/// <summary>Shapes only the displayed targets, leaving measured FFT bands and transition snapshots intact.</summary>
internal static class MusicSpectrumDynamics
{
    internal static float Gain(string? intensity) => intensity switch
    {
        "Soft" => 0.62f,
        "Strong" => 1.32f,
        _ => 1f
    };

    internal static (float Bass, float Treble) Shape(ReadOnlySpan<float> bands, Span<float> targets,
        float gain, bool silk)
    {
        if (!silk && gain == 1f) return default;
        float bass = 0, middle = 0, treble = 0;
        if (silk)
        {
            for (int i = 0; i < 6; i++) bass = Math.Max(bass, bands[i]);
            for (int i = 6; i < 17; i++) middle = Math.Max(middle, bands[i]);
            for (int i = 17; i < 24; i++) treble = Math.Max(treble, bands[i]);
        }

        for (int i = 0; i < targets.Length; i++)
        {
            float level = targets[i];
            if (silk)
            {
                float center = 1f - MathF.Abs(2f * i / Math.Max(1, targets.Length - 1) - 1f);
                level = 0.83f * level + bass * (0.09f + 0.11f * center) + middle * center * 0.15f;
            }
            float x = Math.Max(0f, gain * level);
            // A soft knee keeps the loudest passages moving even at high intensity.
            targets[i] = x < 0.7f ? x : 1f - 0.30f / (1f + (x - 0.7f) / 0.30f);
        }

        return (Math.Min(1f, bass * gain), Math.Min(1f, treble * gain));
    }
}

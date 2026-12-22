namespace DeskBox.Models;

public readonly record struct WidgetContentTransitionProfile(
    int DurationMilliseconds,
    int OutgoingDurationMilliseconds,
    int SwapGapMilliseconds,
    int IncomingDurationMilliseconds,
    double TranslationDistance,
    double IncomingStartOpacity,
    double OutgoingEndOpacity,
    bool UsesMotion,
    WidgetGroupSwitchAnimationEffect Effect)
{
    private const int VerticalTranslationDistance = 6;
    private const int HorizontalTranslationDistance = 12;

    public static WidgetContentTransitionProfile Create(
        bool animationsEnabled,
        bool directional,
        WidgetGroupSwitchAnimationEffect effect = WidgetGroupSwitchAnimationEffect.Vertical,
        double viewportHeight = 0)
    {
        if (!animationsEnabled ||
            effect == WidgetGroupSwitchAnimationEffect.Suppress)
        {
            return new WidgetContentTransitionProfile(
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                UsesMotion: false,
                Effect: WidgetGroupSwitchAnimationEffect.Vertical);
        }

        if (effect == WidgetGroupSwitchAnimationEffect.StackPage && directional &&
            double.IsFinite(viewportHeight) && viewportHeight > 0)
        {
            // Both pages travel together inside the clipped content viewport.
            return new(220, 220, 0, 220, viewportHeight, 1, 1, true, effect);
        }

        bool slides = effect is WidgetGroupSwitchAnimationEffect.Vertical
            or WidgetGroupSwitchAnimationEffect.Horizontal;
        double distance = slides && directional
            ? effect == WidgetGroupSwitchAnimationEffect.Horizontal
                ? HorizontalTranslationDistance
                : VerticalTranslationDistance
            : 0;
        return new WidgetContentTransitionProfile(
            210,
            78,
            12,
            120,
            distance,
            0,
            0,
            UsesMotion: distance > 0,
            Effect: effect);
    }
}

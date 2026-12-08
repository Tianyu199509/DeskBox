#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace DeskBox;

public partial class App
{
    private static async Task CheckTextShadowTransitionAsync(AotManagedUiSmokeResult result)
    {
        if (WindowsCompatibilityService.IsHighContrast)
        {
            result.Steps.Add("TextShadowDisabledInHighContrast");
            return;
        }

        bool wasEnabled = WidgetTextShadow.IsEnabled;
        var root = new Grid();
        var ordinary = new TextBlock { Text = "Ordinary" };
        var textColumn = new StackPanel();
        var transition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(127) };
        var animated = new TextBlock { Text = "Transition", OpacityTransition = transition };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        animated.Loaded += (_, _) => loaded.TrySetResult();
        WidgetTextShadow.SetScope(root, true);
        var window = new Window { Content = root };
        try
        {
            WidgetTextShadow.SetEnabled(false);
            var before = TextShadowDiagnostics.Snapshot();
            WidgetTextShadow.SetCast(ordinary, true);
            WidgetTextShadow.SetCast(animated, true);
            textColumn.Children.Add(ordinary);
            root.Children.Add(textColumn);
            root.Children.Add(animated);
            window.Activate();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            RequireAotManagedUi(result, root.Children.Count == 2 && ordinary.IsLoaded,
                "TextShadowStartsDormant", "The visible text should start without a shadow host.");
            for (int i = 0; i < 6; i++)
            {
                WidgetTextShadow.SetEnabled(true);
                await Task.Delay(50);
            }

            WidgetTextShadow.SetEnabled(true);
            var after = TextShadowDiagnostics.Snapshot();
            bool ordinaryHasShadow = root.Children.IndexOf(textColumn) == 1 &&
                root.Children[0] is Border host &&
                ElementCompositionPreview.GetElementChildVisual(host) is SpriteVisual;
            bool keptTransition = animated.OpacityTransition?.Duration == transition.Duration;
            RequireAotManagedUi(result,
                root.Children.Count == 3 && ordinaryHasShadow && keptTransition &&
                after.TransitionSkips > before.TransitionSkips &&
                after.RetriesScheduled == before.RetriesScheduled,
                "TextShadowTransitionDoesNotRetry",
                $"Children={root.Children.Count}, ordinaryShadow={ordinaryHasShadow}, " +
                $"keptTransition={keptTransition}, skips={after.TransitionSkips - before.TransitionSkips}, " +
                $"retries={after.RetriesScheduled - before.RetriesScheduled}, stops={after.StoppedAfterFailure - before.StoppedAfterFailure}.");
            WidgetTextShadow.SetEnabled(false);
            RequireAotManagedUi(result, root.Children.Count == 2,
                "TextShadowReleasesHost", "Disabling shadows retained an auxiliary visual host.");
        }
        finally
        {
            window.Close();
            WidgetTextShadow.SetEnabled(wasEnabled);
        }
    }
}
#endif

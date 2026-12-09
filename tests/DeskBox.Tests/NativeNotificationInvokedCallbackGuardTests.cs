namespace DeskBox.Tests;

/// <summary>
/// <c>NativeAppNotificationService.OnNotificationInvoked</c> runs on a COM
/// callback thread owned by the notification platform. A managed exception
/// that escapes a native-to-managed callback terminates the process, so the
/// edge is guarded and a platform input map that is missing must not throw.
/// </summary>
public sealed class NativeNotificationInvokedCallbackGuardTests
{
    [Fact]
    public void NotificationInvoked_EdgeIsExceptionGuarded_AndToleratesMissingInputMap()
    {
        // Line endings are normalized so the structural needle below does not
        // depend on the working tree's checkout configuration.
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/NativeAppNotificationService.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        int handlerStart = source.IndexOf(
            "private void OnNotificationInvoked(",
            StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "OnNotificationInvoked handler is missing.");
        string handler = source[handlerStart..];

        int tryIndex = handler.IndexOf(
            "\n        try\n",
            StringComparison.Ordinal);
        int iterateIndex = handler.IndexOf("foreach (var input in inputs)", StringComparison.Ordinal);
        int activatedIndex = handler.IndexOf("_activated(new NativeAppNotificationActivation(", StringComparison.Ordinal);
        int catchIndex = handler.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(tryIndex >= 0, "The COM callback body must be wrapped in try/catch.");
        Assert.True(iterateIndex > tryIndex, "The input-map enumeration must run inside the try block.");
        Assert.True(activatedIndex > iterateIndex, "The activation dispatch must run inside the try block.");
        Assert.True(catchIndex > activatedIndex, "The catch must follow the dispatch.");
        Assert.Contains("App.Log(", handler[catchIndex..], StringComparison.Ordinal);

        // No unguarded platform dereference of the input map is left behind.
        Assert.DoesNotContain("foreach (var input in args.UserInput)", handler, StringComparison.Ordinal);
        Assert.Contains("args.UserInput is { } inputs", handler, StringComparison.Ordinal);
    }
}

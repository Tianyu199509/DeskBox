using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression tests for CW-2 C-02: <see cref="CustomWidgetRuntimeTraceBuffer"/> raises
/// ErrorRecorded synchronously on the recording thread. A throwing observer must not interrupt
/// the caller that records an error, and must not stop other observers from being told.
/// </summary>
public sealed class CustomWidgetRuntimeTraceBufferObserverIsolationTests
{
    private static void ThrowingObserver(CustomWidgetRuntimeTraceEntry entry) =>
        throw new InvalidOperationException("observer boom");

    [Fact]
    public void Record_ThrowingErrorObserver_DoesNotEscapeAndKeepsEntry()
    {
        var buffer = new CustomWidgetRuntimeTraceBuffer();
        buffer.ErrorRecorded += ThrowingObserver;

        Exception? escaped = Record.Exception(() => buffer.Record("script.run", "onTick", ok: false, "boom"));
        buffer.ErrorRecorded -= ThrowingObserver;

        Assert.Null(escaped);
        Assert.Equal(1, buffer.Count);
        Assert.NotNull(buffer.LatestError);
        Assert.Equal("error", buffer.LatestError!.Outcome);
    }

    [Fact]
    public void Record_ThrowingErrorObserver_DoesNotBlockLaterObservers()
    {
        var buffer = new CustomWidgetRuntimeTraceBuffer();
        int laterNotified = 0;
        buffer.ErrorRecorded += ThrowingObserver;
        buffer.ErrorRecorded += _ => Interlocked.Increment(ref laterNotified);

        buffer.Record("script.run", "onTick", ok: false, "boom");

        Assert.Equal(1, Volatile.Read(ref laterNotified));
    }

    [Fact]
    public void Record_OkEntry_DoesNotRaiseErrorRecorded()
    {
        var buffer = new CustomWidgetRuntimeTraceBuffer();
        int raised = 0;
        buffer.ErrorRecorded += _ => Interlocked.Increment(ref raised);

        buffer.Record("state.set", "key", ok: true);

        Assert.Equal(0, Volatile.Read(ref raised));
        Assert.Null(buffer.LatestError);
    }
}

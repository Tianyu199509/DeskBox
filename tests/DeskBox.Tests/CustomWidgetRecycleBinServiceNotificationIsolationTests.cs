using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression tests for CW-2 C-01: subscriber callbacks of the shared Recycle Bin service run on
/// whatever thread is notifying (UI thread, thread pool, or a System.Threading.Timer callback for
/// shell change notifications). One throwing subscriber must not break delivery to the others,
/// escape into the notifying caller, or tear down the process from the timer thread.
/// </summary>
public sealed class CustomWidgetRecycleBinServiceNotificationIsolationTests
{
    // Publishing before the first Subscribe marks the shared service as queried, so Subscribe
    // only delivers the current snapshot inline and never kicks off the real shell query.
    // That keeps these tests free of any background activity.
    private static CustomWidgetRecycleBinService PrepareSharedService()
    {
        CustomWidgetRecycleBinService service = CustomWidgetRecycleBinService.Shared;
        service.PublishCountOverride(0);
        return service;
    }

    private static IDisposable SubscribeThrowing(CustomWidgetRecycleBinService service) =>
        service.Subscribe(
            static _ => throw new InvalidOperationException("subscriber boom"),
            dispatcherQueue: null,
            attachNativeWatcher: false);

    [Fact]
    public void PublishCountOverride_ThrowingSubscriber_DoesNotBlockOtherSubscribers()
    {
        CustomWidgetRecycleBinService service = PrepareSharedService();
        int delivered = 0;

        using IDisposable throwing = SubscribeThrowing(service);
        using IDisposable recorder = service.Subscribe(
            _ => Interlocked.Increment(ref delivered),
            dispatcherQueue: null,
            attachNativeWatcher: false);
        int baseline = Volatile.Read(ref delivered);

        service.PublishCountOverride(7);

        Assert.Equal(baseline + 1, Volatile.Read(ref delivered));
        Assert.Equal(7, service.Current.ItemCount);
    }

    [Fact]
    public void PublishCountOverride_ThrowingSubscriber_DoesNotEscapeToCaller()
    {
        CustomWidgetRecycleBinService service = PrepareSharedService();

        using IDisposable throwing = SubscribeThrowing(service);

        Exception? escaped = Record.Exception(() => service.PublishCountOverride(3));

        Assert.Null(escaped);
        Assert.Equal(3, service.Current.ItemCount);
    }

    [Fact]
    public void Subscribe_ThrowingCallback_SnapshotDeliveryDoesNotEscapeToSubscriber()
    {
        CustomWidgetRecycleBinService service = PrepareSharedService();
        service.PublishCountOverride(5);

        Exception? escaped = Record.Exception(() =>
        {
            using IDisposable throwing = SubscribeThrowing(service);
            service.PublishCountOverride(6);
        });

        Assert.Null(escaped);
        Assert.Equal(6, service.Current.ItemCount);
    }
}

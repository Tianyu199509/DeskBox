namespace DeskBox.Services;

public sealed record BackgroundWorkDiagnostic(long FailedFrameRegistrations, long MergedThumbnailRequests,
    long ExpiredThumbnailRequests, long DeclinedThumbnailRequests, long ThumbnailHighWater,
    long DeclinedShellCommands, long DuplicateShellCommands, long DroppedSettingsEvents,
    long ExhaustedDisplayRestores)
{
    public IconDeliveryDiagnostic? IconDelivery { get; init; }
}

internal static class BackgroundWorkDiagnostics
{
    internal static long FailedFrameRegistrations, MergedThumbnailRequests, ExpiredThumbnailRequests,
        DeclinedThumbnailRequests, DeclinedShellCommands, DuplicateShellCommands,
        DroppedSettingsEvents, ExhaustedDisplayRestores;
    private static long _thumbnailHighWater;

    internal static void ObserveThumbnailCount(int count)
    {
        long previous = Volatile.Read(ref _thumbnailHighWater);
        while (previous < count)
        {
            long observed = Interlocked.CompareExchange(ref _thumbnailHighWater, count, previous);
            if (observed == previous) break;
            previous = observed;
        }
    }

    internal static BackgroundWorkDiagnostic Snapshot() => new(
        Interlocked.Read(ref FailedFrameRegistrations), Interlocked.Read(ref MergedThumbnailRequests),
        Interlocked.Read(ref ExpiredThumbnailRequests), Interlocked.Read(ref DeclinedThumbnailRequests),
        Interlocked.Read(ref _thumbnailHighWater), Interlocked.Read(ref DeclinedShellCommands),
        Interlocked.Read(ref DuplicateShellCommands), Interlocked.Read(ref DroppedSettingsEvents),
        Interlocked.Read(ref ExhaustedDisplayRestores)) { IconDelivery = IconDeliveryDiagnostics.Snapshot() };
}

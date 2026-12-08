using DeskBox.Services.Audio;

namespace DeskBox.Services;

public readonly record struct MusicTimelineDiagnosticSample(
    DateTimeOffset AtUtc, string Update, int? SessionToken, MusicPlaybackState ReportedState,
    double? RawSeconds, double? DurationSeconds, DateTimeOffset? PositionUpdatedUtc,
    double PreviousDisplaySeconds, double DisplaySeconds, bool HasPlayableMedia);

public sealed record MusicPlaybackDiagnostic(
    int SpectrumSubscriptions, int CaptureWorkers, int OpenCaptureStreams, int SpectrumFrameTimers,
    MusicTimelineDiagnosticSample[] RecentSamples);

internal static class MusicPlaybackDiagnostics
{
    private const int Capacity = 32;
    private static readonly Queue<MusicTimelineDiagnosticSample> s_samples = new(Capacity);
    private static int s_runningFrameTimers;

    internal static void FrameTimerStarted() => Interlocked.Increment(ref s_runningFrameTimers);
    internal static void FrameTimerStopped() => Interlocked.Decrement(ref s_runningFrameTimers);

    internal static void Record(MusicTimelineDiagnosticSample sample)
    {
        lock (s_samples)
        {
            if (s_samples.Count == Capacity) s_samples.Dequeue();
            s_samples.Enqueue(sample);
        }
    }

    internal static MusicPlaybackDiagnostic Snapshot()
    {
        var (subscriptions, workers, streams) = MusicSpectrumService.Shared.GetCaptureCounts();
        lock (s_samples)
        {
            return new(subscriptions, workers, streams, Volatile.Read(ref s_runningFrameTimers), s_samples.ToArray());
        }
    }
}

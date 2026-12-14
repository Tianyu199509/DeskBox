using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBox.Services;

public enum StartupSource { Unspecified, ScheduledTask, Run, Restart, Store }
public enum StartupStage { Entry, Xaml, Dispatcher, Restoring, Restored, Ready, Failed }

// Deliberately bounded, typed and free of file names, arguments and widget data.
// This record describes login launches only. Opening Settings manually after a
// crash must not erase the last attempt.
public sealed record StartupAttempt(
    DateTimeOffset StartedUtc,
    StartupSource Source,
    StartupStage Stage,
    int PreviousFailures,
    long? FirstVisibleMs = null,
    long? FirstReadyMs = null,
    long? RestoredMs = null,
    long? ReadyMs = null,
    long? DesktopLayerMs = null,
    bool Hidden = false)
{
    [JsonIgnore]
    public bool RecommendCompatibility => Source == StartupSource.ScheduledTask &&
        Stage != StartupStage.Ready && PreviousFailures >= 1;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StartupAttempt))]
internal sealed partial class StartupAttemptJsonContext : JsonSerializerContext { }

internal sealed class StartupAttemptLog(string file)
{
    private readonly object _gate = new();
    private FileStream? _lease;
    private StartupAttempt? _before;
    private StartupAttempt? _active;

    internal StartupAttempt? Read()
    {
        lock (_gate)
        {
            if (_active is not null) return _active;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 4096) return null;
                var attempt = JsonSerializer.Deserialize(stream, StartupAttemptJsonContext.Default.StartupAttempt);
                return attempt is not null && Enum.IsDefined(attempt.Stage) && Enum.IsDefined(attempt.Source) &&
                    attempt.StartedUtc != default && attempt.PreviousFailures is >= 0 and <= 3 ? attempt : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    internal bool Begin(StartupSource source, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_active is not null) return false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                // A simultaneous Run/Restart activation can reach Main before the
                // primary instance mutex exists. Only one launch owns this record.
                _lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                _before = Read();
                int failures = 0;
                if (_before is { Stage: not StartupStage.Ready } prior &&
                    now >= prior.StartedUtc && now - prior.StartedUtc <= TimeSpan.FromDays(7))
                    failures = Math.Min(3, prior.PreviousFailures + 1);
                _active = new StartupAttempt(now, source, StartupStage.Entry, failures);
                Save(_active);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Close();
                return false;
            }
        }
    }

    internal void Advance(StartupStage stage, long ageMs, bool hidden = false)
    {
        lock (_gate)
        {
            if (_active is not { } active || active.Stage >= stage || active.Stage == StartupStage.Ready) return;
            _active = active with
            {
                Stage = stage,
                Hidden = hidden || active.Hidden,
                RestoredMs = stage == StartupStage.Restored ? ageMs : active.RestoredMs,
                ReadyMs = stage == StartupStage.Ready ? ageMs : active.ReadyMs
            };
            Save(_active);
            if (stage is StartupStage.Ready or StartupStage.Failed) Close();
        }
    }

    internal void RecordContentReady(long ageMs)
    {
        lock (_gate)
        {
            if (_active is { FirstReadyMs: null, Stage: < StartupStage.Ready } active)
                _active = active with { FirstReadyMs = ageMs };
        }
    }

    internal void RecordPresentation(long ageMs, bool desktop)
    {
        lock (_gate)
        {
            if (_active is not { } active || active.Stage == StartupStage.Failed) return;
            if (desktop)
                _active = active with { DesktopLayerMs = ageMs };
            else if (active.FirstVisibleMs is null && !active.Hidden && active.Stage < StartupStage.Ready)
                _active = active with { FirstVisibleMs = ageMs };
            else return;
            // Before completion the next phase flushes the presentation time.
            if (active.Stage == StartupStage.Ready) Save(_active);
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_lease is null) return;
            if (_before is not null) Save(_before);
            else
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            _active = null;
            Close();
        }
    }

    private void Close()
    {
        _lease?.Dispose();
        _lease = null;
    }

    private void Save(StartupAttempt attempt)
    {
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(attempt, StartupAttemptJsonContext.Default.StartupAttempt);
            string temp = file + ".tmp";
            File.WriteAllBytes(temp, data);
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unavailable diagnostics file must not prevent login.
        }
    }
}

internal static class StartupHealth
{
    private static readonly Lazy<StartupAttemptLog> Log = new(() => new StartupAttemptLog(
        Path.Combine(DeskBoxDataPathService.Current.RootPath, AppDistributionService.Current.IsMicrosoftStore
            ? "startup-last-store.json" : "startup-last-direct.json")));

    internal static bool Recovering { get; private set; }
    internal static StartupAttempt? Last => Log.Value.Read();

    internal static void Begin(StartupSource source)
    {
        if (DeskBoxDataPathService.Current.IsConfiguredCustomRootUnavailable) return;
        if (Log.Value.Begin(source, DateTimeOffset.UtcNow))
            Recovering = Last is { PreviousFailures: > 0 };
    }

    internal static void Advance(StartupStage stage, long ageMs = 0, bool hidden = false)
    {
        if (Log.IsValueCreated) Log.Value.Advance(stage, ageMs, hidden);
    }

    internal static void ContentReady(long ageMs)
    {
        if (Log.IsValueCreated) Log.Value.RecordContentReady(ageMs);
    }

    internal static void Present(long ageMs, bool desktop = false)
    {
        if (Log.IsValueCreated) Log.Value.RecordPresentation(ageMs, desktop);
    }

    internal static void Cancel()
    {
        if (Log.IsValueCreated) Log.Value.Cancel();
    }
}

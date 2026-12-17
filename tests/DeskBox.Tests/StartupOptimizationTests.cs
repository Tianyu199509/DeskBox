using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StartupOptimizationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Startup.Tests", Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_root, "attempt.json");

    [Theory]
    [InlineData(StartupPreference.Fast)]
    [InlineData(StartupPreference.Compatible)]
    [InlineData(StartupPreference.Automatic)]
    public void Preference_RoundTrips_SeparatelyFromLegacyMode(StartupPreference preference)
    {
        var settings = new AppSettings { AutoStartMode = StartupMode.Standard, AutoStartPreference = preference };
        string json = System.Text.Json.JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        var restored = System.Text.Json.JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        Assert.Equal(StartupMode.Standard, restored.AutoStartMode);
        Assert.Equal(preference, restored.AutoStartPreference);
        Assert.Equal(preference != StartupPreference.Automatic, json.Contains("autoStartPreference"));
    }

    [Fact]
    public void Journal_DuplicateCannotOverwrite_AndHandoffRestoresPrevious()
    {
        var log = new StartupAttemptLog(FilePath);
        var now = DateTimeOffset.UtcNow;
        Assert.True(log.Begin(StartupSource.Run, now));
        var twin = new StartupAttemptLog(FilePath);
        Assert.False(twin.Begin(StartupSource.Restart, now));
        log.Advance(StartupStage.Dispatcher, 100);
        log.RecordPresentation(160, false);
        log.RecordContentReady(380);
        log.Advance(StartupStage.Restored, 820);
        log.Advance(StartupStage.Ready, 900);
        log.RecordPresentation(1500, true);
        var previous = twin.Read()!;
        Assert.Equal(StartupSource.Run, previous.Source);
        Assert.Equal(160, previous.FirstVisibleMs);
        Assert.Equal(380, previous.FirstReadyMs);
        Assert.Equal(820, previous.RestoredMs);
        Assert.Equal(900, previous.ReadyMs);
        Assert.Equal(1500, previous.DesktopLayerMs);
        Assert.True(twin.Begin(StartupSource.ScheduledTask, now.AddDays(1)));
        twin.Cancel();
        Assert.Equal(previous, new StartupAttemptLog(FilePath).Read());
    }

    [Fact]
    public void Journal_InterruptedBeforeXaml_EntersRecovery_ThenResetsAfterSuccess()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(FilePath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new StartupAttempt(now, StartupSource.ScheduledTask, StartupStage.Entry, 0),
            StartupAttemptJsonContext.Default.StartupAttempt));
        var log = new StartupAttemptLog(FilePath);
        Assert.True(log.Begin(StartupSource.ScheduledTask, now.AddMinutes(1)));
        Assert.Equal(1, log.Read()!.PreviousFailures);
        log.Advance(StartupStage.Failed, 5);
        Assert.True(new StartupAttemptLog(FilePath).Read()!.RecommendCompatibility);
        var recovery = new StartupAttemptLog(FilePath);
        Assert.True(recovery.Begin(StartupSource.ScheduledTask, now.AddMinutes(2)));
        recovery.Advance(StartupStage.Restored, 310, hidden: true);
        recovery.Advance(StartupStage.Ready, 470);
        recovery.RecordPresentation(8000, false);
        Assert.Null(recovery.Read()!.FirstVisibleMs);
        Assert.False(recovery.Read()!.RecommendCompatibility);
        var next = new StartupAttemptLog(FilePath);
        Assert.True(next.Begin(StartupSource.Run, now.AddHours(2)));
        Assert.Equal(0, next.Read()!.PreviousFailures);
        next.Cancel();
    }

    [Fact]
    public void Journal_CorruptOrOldFileDoesNotPreventStartup()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(FilePath, "{");
        var log = new StartupAttemptLog(FilePath);
        Assert.Null(log.Read());
        Assert.True(log.Begin(StartupSource.Store, DateTimeOffset.UtcNow.AddDays(-8)));
        log.Advance(StartupStage.Failed, 1);
        var current = new StartupAttemptLog(FilePath);
        Assert.True(current.Begin(StartupSource.Store, DateTimeOffset.UtcNow));
        Assert.Equal(0, current.Read()!.PreviousFailures);
        current.Cancel();
    }

    [Theory]
    [InlineData(false, 5000, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 200, 200)]
    [InlineData(true, 5000, 3000)]
    public void ShellWait_OnlyOnRecoveryAndAlwaysBounded(bool recovering, int readyAt, int expected)
    {
        int elapsed = 0;
        int waited = StartupRecovery.WaitForShell(recovering, () => elapsed >= readyAt, ms => elapsed += ms);
        Assert.Equal(expected, waited);
        Assert.Equal(expected, elapsed);
    }

    [Fact]
    public void Prioritization_IsStable_AndDoesNotMutateLayout()
    {
        WidgetConfig[] source =
        [
            new() { WidgetKind = WidgetKind.Weather }, new() { WidgetKind = WidgetKind.File },
            new() { WidgetKind = WidgetKind.Todo }, new() { WidgetKind = WidgetKind.Custom },
            new() { WidgetKind = WidgetKind.File }
        ];
        var result = StartupWidgetRestoreRunner.Prioritize(source, hidden: false);
        Assert.Equal(new[] { source[1], source[4], source[2], source[0], source[3] }, result);
        Assert.Same(source, StartupWidgetRestoreRunner.Prioritize(source, hidden: true));
        Assert.Equal(WidgetKind.Weather, source[0].WidgetKind);
        Assert.True(StartupWidgetRestoreRunner.CanShowPendingShell(source[1], false, false));
        Assert.False(StartupWidgetRestoreRunner.CanShowPendingShell(source[1], true, false));
        Assert.False(StartupWidgetRestoreRunner.CanShowPendingShell(source[1], false, true));
        Assert.False(StartupWidgetRestoreRunner.CanShowPendingShell(source[0], false, false));
        source[1].IsCollapsed = true;
        Assert.False(StartupWidgetRestoreRunner.CanShowPendingShell(source[1], false, false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

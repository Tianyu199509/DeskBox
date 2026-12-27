using System.Text.Json;
using System.Collections.Concurrent;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class PublicShortcutOrganizationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", "public-shortcuts-" + Guid.NewGuid().ToString("N"));
    private string Personal => Path.Combine(_root, "personal");
    private string Shared => Path.Combine(_root, "shared");
    private string Target => Path.Combine(_root, "widget");
    private readonly SettingsService _settings;
    private readonly ConcurrentQueue<DesktopAutoOrganizationCompleted> _moves = new();
    private readonly ConcurrentQueue<int> _reviews = new();
    private readonly ConcurrentQueue<DesktopShortcutAutoUpdateCompleted> _updates = new();
    private long _offset;

    public PublicShortcutOrganizationTests()
    {
        Directory.CreateDirectory(Personal);
        Directory.CreateDirectory(Shared);
        Directory.CreateDirectory(Target);
        _settings = new SettingsService(Path.Combine(_root, "settings"));
        var settings = _settings.Settings;
        settings.DefaultManagedStorageRootPath = Path.Combine(_root, "storage");
        settings.DesktopAutoOrganizationEnabled = true;
        settings.DesktopShortcutAutoUpdateEnabled = false;
        settings.DesktopAutoOrganizePublicShortcuts = true;
        settings.DesktopPublicShortcutsBaselineUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        settings.Widgets.Add(new WidgetConfig
        {
            Id = "apps", Name = "Apps", WidgetKind = WidgetKind.File,
            MappedFolderPath = Target, FollowsDefaultStoragePath = false
        });
        settings.DesktopOrganizationRules.Add(new DesktopOrganizationRule
        {
            TargetWidgetId = "apps", Extensions = [".lnk", ".url", ".txt"]
        });
    }

    private DesktopAutoOrganizationWatcher Watch()
    {
        var files = new FileService();
        var organizer = TestOrganizerServices.Create(_settings, files, () => Personal,
            recoveryJournalPath: Path.Combine(_root, "recovery.json"),
            shortcutBackupRootPath: Path.Combine(_root, "backup"));
        var manager = new WidgetManager(_settings, files, organizer, new ThemeService(_settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick"))),
            () => Personal, recycleManagedFolderDeletes: false);
        var watcher = new DesktopAutoOrganizationWatcher(_settings, organizer, manager,
            () => Personal, () => DateTimeOffset.UtcNow.AddSeconds(Interlocked.Read(ref _offset)),
            static (_, token) => Task.Delay(15, token), () => false, () => Shared);
        watcher.ItemOrganized += _moves.Enqueue;
        watcher.PublicReviewRequested += _reviews.Enqueue;
        watcher.ShortcutAutoUpdated += _updates.Enqueue;
        watcher.Start();
        return watcher;
    }

    private async Task SettleAsync(Func<bool> ready)
    {
        for (int i = 0; i < 90; i++)
        {
            await Task.Delay(100);
            if (ready()) return;
            if (i % 10 == 2) Interlocked.Add(ref _offset, 20);
        }
        Assert.True(ready(), "Watcher did not reach the expected state.");
    }

    private string Add(string name, bool readOnly = false)
    {
        string path = Path.Combine(Shared, name);
        File.WriteAllText(path, "[InternetShortcut]\r\nURL=https://example.org/" + name + "\r\n");
        if (readOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        return path;
    }

    [Fact]
    public async Task Preview_UncheckedSourcesStayVisible_SingleClickAndDragDoNotSelectSiblings()
    {
        string a = Add("A.lnk");
        string b = Add("B.url");
        string blocked = Add("locked.crdownload");
        var scan = await new DesktopOrganizationScanner(new DesktopOrganizationClassifier(), () => Personal, () => Shared).ScanAsync();
        var planner = new DesktopOrganizationPlanner(new DesktopOrganizationRuleResolver());
        DesktopOrganizationPlan Plan(bool include = false, IReadOnlyCollection<string>? optional = null) =>
            planner.CreatePlan(scan, _settings.Settings.DefaultManagedStorageRootPath, [], [],
                includePublicDesktop: include, optedInSourcePaths: optional?.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var session = new DesktopOrganizationWorkbenchSession(
            (_, optional) => Plan(optional: optional), () => new Dictionary<string, WidgetConfig>());
        session.SetInitialPlan(Plan());
        Assert.Equal(3, session.CalculateSummary().RetainedCount);
        Assert.Equal(0, session.CalculateSummary().SelectedCount);
        Assert.Equal(0, session.IncludeItems([blocked]).MovedCount);
        Assert.Equal(1, session.IncludeItems([a]).MovedCount);
        session.ApplyRescanPlan(Plan());
        Assert.Equal(1, session.CalculateSummary().SelectedCount);
        Assert.False(session.BasePlan!.IncludePublicDesktop);
        Assert.True(session.EffectivePlan!.IncludePublicDesktop);
        Assert.Equal(a, Assert.Single(session.EffectivePlan.Targets.SelectMany(t => t.Items)).SourcePath);
        session.ExcludeItems([a]);
        Assert.False(session.EffectivePlan!.IncludePublicDesktop);
        var box = session.CreateEmptyCustomBox();
        Assert.Equal(1, session.MoveItemsToBucket([b], box.WidgetId).MovedCount);
        Assert.Equal(b, Assert.Single(session.EffectivePlan!.Targets.Single(t => t.TargetWidgetId == box.WidgetId).Items).SourcePath);
        session.UpdateSourceScopes(Plan(), DesktopOrganizationSourceScope.Public);
        Assert.Equal(0, session.CalculateSummary().SelectedCount);
        session.UpdateSourceScopes(Plan(true), DesktopOrganizationSourceScope.Public);
        Assert.Equal(2, session.CalculateSummary().SelectedCount);
        Assert.Equal(1, session.CalculateSummary().RetainedCount);
    }

    [Fact]
    public async Task Watcher_PublicOnly_MovesNewShortcutsWithoutUpdater_KeepsExistingAndNonShortcuts()
    {
        _settings.Settings.DesktopAutoOrganizePersonal = false;
        string old = Add("old.url");
        File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        using var watcher = Watch();
        Assert.True(watcher.IsPublicWatcherAllocatedForTesting);
        string personal = Path.Combine(Personal, "private.txt");
        File.WriteAllText(personal, "keep");
        string doc = Add("shared.txt");
        string shortcut = Add("New.url");
        await SettleAsync(() => !_moves.IsEmpty);
        Assert.True(File.Exists(old));
        Assert.True(File.Exists(doc));
        Assert.True(File.Exists(personal));
        Assert.False(File.Exists(shortcut));
        Assert.True(File.Exists(Path.Combine(Target, "New.url")));
        Assert.Empty(_reviews);
        var receipt = Assert.Single(_settings.OrganizationHistory.Entries);
        Assert.Equal(DesktopOrganizationSourceScope.Public, Assert.Single(receipt.Items).SourceScope);
        Assert.True(receipt.CanUndo);
        Assert.Equal(receipt.Id, Assert.Single(_moves).HistoryId);
    }

    [Fact]
    public async Task Watcher_TogglePublicWithUpdaterAlreadyRunning_DoesNotSweepOlderShortcuts()
    {
        _settings.Settings.DesktopAutoOrganizePublicShortcuts = false;
        _settings.Settings.DesktopPublicShortcutsBaselineUtc = null;
        _settings.Settings.DesktopShortcutAutoUpdateEnabled = true;
        _settings.Settings.DesktopShortcutAutoUpdateBaselineUtc = DateTimeOffset.UtcNow.AddDays(-2);
        string existing = Add("existing.url");
        File.SetCreationTimeUtc(existing, DateTime.UtcNow.AddDays(-1));
        using var watcher = Watch();
        Assert.True(watcher.IsPublicWatcherAllocatedForTesting);
        _settings.Settings.DesktopAutoOrganizePublicShortcuts = true;
        _settings.Settings.DesktopPublicShortcutsBaselineUtc = DateTimeOffset.UtcNow;
        await _settings.SaveAsync();
        File.AppendAllText(existing, "IconIndex=4");
        string added = Add("after.url");
        await SettleAsync(() => !_moves.IsEmpty);
        Assert.Equal("after.url", Assert.Single(_moves).FileName);
        Assert.True(File.Exists(existing));
        Assert.False(File.Exists(added));
        var reloaded = new SettingsService(Path.Combine(_root, "settings"));
        await reloaded.LoadAsync();
        Assert.True(reloaded.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(_settings.Settings.DesktopPublicShortcutsBaselineUtc,
            reloaded.Settings.DesktopPublicShortcutsBaselineUtc);
    }

    [Fact]
    public async Task Watcher_RuleDisabledBeforeProcessing_DoesNotQueueOrMove()
    {
        using var watcher = Watch();
        string item = Add("protected.url", true);
        _settings.Settings.DesktopOrganizationRules.Single().IsEnabled = false;
        await _settings.SaveAsync();
        await Task.Delay(250);
        Interlocked.Add(ref _offset, 20);
        await Task.Delay(350);
        Assert.True(File.Exists(item));
        Assert.Empty(_moves);
        Assert.Empty(watcher.GetPendingReviews());
    }

    [Fact]
    public async Task Watcher_ProtectedBatch_PersistsWithoutRepeatedNotice_AndRejectsReplacement()
    {
        string a = Add("a.url", true);
        string b = Add("b.lnk", true);
        using (var watcher = Watch())
        {
            await SettleAsync(() => !_reviews.IsEmpty);
            Assert.Equal(2, Assert.Single(_reviews));
            Assert.Equal(2, watcher.GetPendingReviews().Count);
            Assert.Empty(_moves);
            Assert.Empty(_settings.OrganizationHistory.Entries);
        }
        File.SetAttributes(a, FileAttributes.Normal);
        File.WriteAllText(a, "changed outside DeskBox");
        File.SetCreationTimeUtc(a, DateTime.UtcNow.AddDays(-1));
        using var restarted = Watch();
        Assert.Equal(b, Assert.Single(restarted.GetPendingReviews()));
        Interlocked.Add(ref _offset, 30);
        await Task.Delay(2400);
        Assert.Single(_reviews);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.Empty(_moves);
        _settings.Settings.DesktopAutoOrganizePublicShortcuts = false;
        await _settings.SaveAsync();
        Assert.False(restarted.IsPublicWatcherAllocatedForTesting);
        Assert.Empty(restarted.GetPendingReviews());
    }

    [Fact]
    public async Task Watcher_IndependentUpdaterTakesPriority_AndDoesNotMoveOlderOrExcludedItems()
    {
        _settings.Settings.DesktopShortcutAutoUpdateEnabled = true;
        _settings.Settings.DesktopShortcutAutoUpdateBaselineUtc = DateTimeOffset.UtcNow.AddDays(-2);
        string old = Add("old.url");
        File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        string match = Add("existing.url");
        File.Copy(match, Path.Combine(Target, "existing.url"));
        File.AppendAllText(match, "IconIndex=3");
        string fresh = Add("new.url");
        using var watcher = Watch();
        await SettleAsync(() => !_updates.IsEmpty && !_moves.IsEmpty);
        Assert.Single(_updates);
        Assert.Equal("new.url", Assert.Single(_moves).FileName);
        Assert.False(File.Exists(match));
        Assert.False(File.Exists(fresh));
        Assert.True(File.Exists(old));
        Assert.Equal(2, Directory.GetFiles(Target).Length);
    }

    [Fact]
    public async Task LegacyPersonalSettings_UpgradeAndPublicOnlyWireFormat_KeepConsentSeparate()
    {
        string legacy = """{"schemaVersion":22,"desktopAutoOrganizationEnabled":true,"desktopAutoOrganizationBaselineUtc":"2026-12-01T00:00:00Z"}""";
        var context = SettingsJsonContext.Default.AppSettings;
        var previous = JsonSerializer.Deserialize(legacy, context)!;
        var (upgraded, changed) = new SettingsMigrationPipeline().RunMigrationsOnCopy(previous);
        Assert.True(changed);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, upgraded.SchemaVersion);
        Assert.True(upgraded.DesktopAutoOrganizationEnabled);
        Assert.True(upgraded.DesktopAutoOrganizePersonal);
        Assert.False(upgraded.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(previous.DesktopAutoOrganizationBaselineUtc, upgraded.DesktopAutoOrganizationBaselineUtc);

        upgraded.DesktopAutoOrganizePersonal = false;
        upgraded.DesktopAutoOrganizePublicShortcuts = true;
        upgraded.DesktopPublicShortcutsBaselineUtc = DateTimeOffset.UtcNow;
        string json = JsonSerializer.Serialize(upgraded, context);
        using var wire = JsonDocument.Parse(json);
        Assert.False(wire.RootElement.GetProperty("desktopAutoOrganizationEnabled").GetBoolean());
        var restored = JsonSerializer.Deserialize(json, context)!;
        Assert.True(restored.DesktopAutoOrganizationEnabled);
        Assert.False(restored.DesktopAutoOrganizePersonal);
        Assert.True(restored.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(upgraded.DesktopPublicShortcutsBaselineUtc, restored.DesktopPublicShortcutsBaselineUtc);
        var reordered = JsonSerializer.Deserialize(
            """{"desktopAutoOrganizationMasterEnabled":true,"desktopAutoOrganizationEnabled":false,"desktopAutoOrganizePersonal":false,"desktopAutoOrganizePublicShortcuts":true}""", context)!;
        Assert.True(reordered.DesktopAutoOrganizationEnabled);

        _settings.Settings.DesktopAutoOrganizePersonal = false;
        Assert.True(await _settings.SaveCheckedAsync());
        var reloaded = new SettingsService(Path.Combine(_root, "settings"));
        await reloaded.LoadAsync();
        Assert.True(reloaded.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(reloaded.Settings.DesktopAutoOrganizePersonal);
        Assert.True(reloaded.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Fact]
    public async Task Watcher_PersonalReactivationAndRestart_DoNotAdoptOlderUpdaterCandidates()
    {
        var settings = _settings.Settings;
        settings.DesktopAutoOrganizePersonal = false;
        settings.DesktopShortcutAutoUpdateEnabled = true;
        settings.DesktopShortcutAutoUpdateBaselineUtc = DateTimeOffset.UtcNow.AddDays(-3);
        string shortcut = Path.Combine(Personal, "Before.url");
        string document = Path.Combine(Personal, "Before.txt");
        File.WriteAllText(shortcut, "[InternetShortcut]\r\nURL=https://example.org/old");
        File.WriteAllText(document, "personal");
        foreach (var path in new[] { shortcut, document })
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        using (var watcher = Watch())
        {
            settings.DesktopAutoOrganizePersonal = true;
            settings.DesktopAutoOrganizationBaselineUtc = DateTimeOffset.UtcNow;
            await _settings.SaveAsync();
            File.AppendAllText(shortcut, "\r\nIconIndex=1");
            File.WriteAllText(Path.Combine(Personal, "First.txt"), "new");
            await SettleAsync(() => _moves.Any(move => move.FileName == "First.txt"));
        }
        using (var restarted = Watch())
        {
            File.WriteAllText(Path.Combine(Personal, "Second.txt"), "new");
            await SettleAsync(() => _moves.Any(move => move.FileName == "Second.txt"));
            await Task.Delay(250);
            Assert.True(File.Exists(shortcut));
            Assert.True(File.Exists(document));
            Assert.Equal(2, _moves.Count);
        }
    }

    [Fact]
    public async Task Watcher_LiveArrivalWithPreservedTimes_IsDistinctFromEditingExistingShortcut()
    {
        _settings.Settings.DesktopShortcutAutoUpdateEnabled = true;
        string existing = Add("existing.url");
        string staging = Path.Combine(_root, "staged.url");
        File.WriteAllText(staging, "[InternetShortcut]\r\nURL=https://example.org/staged");
        foreach (string path in new[] { existing, staging })
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        using var watcher = Watch();
        string arrived = Path.Combine(Shared, "arrived.url");
        File.Move(staging, arrived);
        File.AppendAllText(arrived, "\r\nIconIndex=2");
        File.AppendAllText(existing, "\r\nIconIndex=1");
        await SettleAsync(() => !_moves.IsEmpty);
        Assert.Equal("arrived.url", Assert.Single(_moves).FileName);
        Assert.True(File.Exists(existing));
        Assert.False(File.Exists(arrived));
    }

    [Fact]
    public async Task Review_LiveArrivalWithOldCreationTime_RemainsReviewableAfterRestart()
    {
        string staged = Path.Combine(_root, "staged.url");
        File.WriteAllText(staged, "[InternetShortcut]\r\nURL=https://example.org/old-date");
        File.SetCreationTimeUtc(staged, DateTime.UtcNow.AddDays(-3));
        File.SetAttributes(staged, FileAttributes.ReadOnly);
        string arrived = Path.Combine(Shared, "review.url");
        using (var watcher = Watch())
        {
            File.Move(staged, arrived);
            await SettleAsync(() => watcher.GetPendingReviews().Contains(arrived));
        }
        using var restarted = Watch();
        Assert.Equal(arrived, Assert.Single(restarted.GetPendingReviews()));
        Assert.True(File.Exists(arrived));
        Assert.Empty(_moves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Watcher_RechecksRuleAndTargetBeforeReviewNotification(bool pause)
    {
        string path = Add("confirm.url", true);
        using var watcher = Watch();
        await SettleAsync(() => watcher.GetPendingReviews().Contains(path));
        if (pause)
        {
            _settings.Settings.DesktopOrganizationRules.Single().IsEnabled = false;
            await _settings.SaveAsync();
        }
        else Directory.Delete(Target);
        Assert.Empty(watcher.GetPendingReviews());
        await Task.Delay(2400);
        Assert.Empty(_reviews);
        Assert.True(File.Exists(path));
        Assert.Empty(_moves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_ReplacementCannotInheritSelectionOrPassExecutionValidation(bool folder)
    {
        string path = Add("original.url", true);
        using var watcher = Watch();
        await SettleAsync(() => watcher.GetPendingReviews().Contains(path));
        var scanner = new DesktopOrganizationScanner(new DesktopOrganizationClassifier(), () => Personal, () => Shared);
        var planner = new DesktopOrganizationPlanner(new DesktopOrganizationRuleResolver());
        async Task<DesktopOrganizationPlan> Scan() => planner.CreatePlan(await scanner.ScanAsync(),
            _settings.Settings.DefaultManagedStorageRootPath, _settings.Settings.Widgets,
            _settings.Settings.DesktopOrganizationRules, includePersonalDesktop: false, includePublicDesktop: false);
        var files = new FileService();
        var organizer = TestOrganizerServices.Create(_settings, files, () => Personal);
        var manager = new WidgetManager(_settings, files, organizer, new ThemeService(_settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick"))),
            () => Personal, recycleManagedFolderDeletes: false);
        var coordinator = new DesktopOrganizationCoordinator(_settings, files, manager, organizer, new LocalizationService(_settings));
        var session = new DesktopOrganizationWorkbenchSession(
            (plan, paths) => coordinator.CreatePreviewPlanWithOptionalItems(plan, paths), coordinator.GetActiveFileWidgetsById);
        var scan = await Scan();
        session.SetInitialPlan(scan);
        session.IncludeItems(watcher.GetPendingReviews(scan.SourceItems));
        var original = Assert.Single(session.EffectivePlan!.Targets.SelectMany(t => t.Items));
        string moved = Path.Combine(_root, "elsewhere.url");
        File.SetAttributes(path, FileAttributes.Normal);
        File.Move(path, moved);
        if (folder)
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "other-user.txt"), "keep");
        }
        else
        {
            File.Copy(moved, path);
            File.SetCreationTimeUtc(path, File.GetCreationTimeUtc(moved));
            File.SetLastWriteTimeUtc(path, original.LastWriteTimeUtc);
        }

        Assert.ThrowsAny<IOException>(() => DesktopOrganizationTransaction.RevalidateSource(original));
        var updated = await Scan();
        var change = session.ApplyRescanPlan(updated);
        Assert.Equal(1, change.AddedCount);
        Assert.Empty(watcher.GetPendingReviews(updated.SourceItems));
        Assert.Empty(session.OptionalIncludedPaths);
        Assert.Equal(0, session.CalculateSummary().SelectedCount);
        Assert.Empty(session.EffectivePlan!.Targets);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (string file in Directory.GetFiles(Shared))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }
}

using DeskBox.Contracts;
using DeskBox.Features.Performance;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Batch 50 — the facade-retirement closing batch's performance tests. The
/// performance section (plus the General section's inline preset combo)
/// re-binds to the performance editor; the section's eleven custom-mode
/// local-lambda facade writes, the preset write and the quiescence trim
/// switch move to the performance coordinator. These tests pin the editor's
/// behavior (policy-resolved projection, write-through with the custom-mode
/// switch, decorative-toggle derived flag, trim-switch write owners,
/// external sync without write-back) and the migration pattern itself
/// (XAML paths, AOT bridges, General-combo element DataContexts, shell
/// facade removal).
/// </summary>
public sealed class PerformanceSettingsEditorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    private static readonly Func<string, string> PassthroughLocalize = static key => key;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static (SettingsService Settings, PerformanceSettingsCoordinator Coordinator,
        InteractionSettingsCoordinator Interaction, PerformanceSettingsViewModel Editor) CreateEditor(
        string root,
        Action<SettingsService>? arrange = null)
    {
        var settings = new SettingsService(root);
        // Runtime SettingsService always runs LoadAsync before the editor binds,
        // stamping SchemaVersion to CurrentSchemaVersion; keep the helper aligned
        // so round-trip Save/Load tests don't trigger legacy v7->v8 migration.
        settings.Settings.SchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion;
        arrange?.Invoke(settings);
        var coordinator = new PerformanceSettingsCoordinator(settings);
        var interaction = new InteractionSettingsCoordinator(settings);
        return (settings, coordinator, interaction,
            new PerformanceSettingsViewModel(coordinator, interaction, PassthroughLocalize, () => false));
    }

    [Fact]
    public async Task ResponsivePreset_PreservesCustomValuesUntilChosenAndCanUndo()
    {
        var (service, _, _, editor) = CreateEditor(_root, settings =>
        {
            var p = settings.Settings.Performance;
            p.PerformanceMode = PerformanceOptionKinds.ModeCustom;
            p.HiddenCacheCleanupDelaySeconds = 60;
            p.HiddenCacheCleanupScope = PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable;
            p.PerformanceCacheBudget = PerformanceOptionKinds.CacheBudgetSmall;
            p.KeepCapsuleContentWarm = false;
        });
        var prefs = service.Settings.Performance;
        Assert.False(editor.CanUndoMode);
        Assert.Equal(60, prefs.HiddenCacheCleanupDelaySeconds);
        editor.SelectedPerformanceMode = PerformanceOptionKinds.ModeResponsive;
        Assert.True(editor.CanUndoMode);
        Assert.Equal(PerformanceOptionKinds.CacheBudgetLarge, prefs.PerformanceCacheBudget);
        Assert.Equal(300, prefs.HiddenCacheCleanupDelaySeconds);
        Assert.True(prefs.KeepCapsuleContentWarm);
        Assert.True(await service.SaveCheckedAsync());
        var reopened = new SettingsService(_root);
        await reopened.LoadAsync();
        Assert.Equal(PerformanceOptionKinds.ModeResponsive, reopened.Settings.Performance.PerformanceMode);
        editor.UndoMode();
        Assert.False(editor.CanUndoMode);
        Assert.Equal(PerformanceOptionKinds.ModeCustom, prefs.PerformanceMode);
        Assert.Equal(60, prefs.HiddenCacheCleanupDelaySeconds);
        Assert.Equal(PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable, prefs.HiddenCacheCleanupScope);
        Assert.Equal(PerformanceOptionKinds.CacheBudgetSmall, prefs.PerformanceCacheBudget);
        Assert.False(prefs.KeepCapsuleContentWarm);
    }

    [Fact]
    public void Constructor_ProjectsThePolicyResolvedSnapshot()
    {
        (_, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root,
            settings =>
            {
                settings.Settings.Performance.PerformanceMode =
                    PerformanceOptionKinds.ModeResourceSaver;
                settings.Settings.Performance.HiddenCacheCleanupDelaySeconds =
                    PerformanceOptionKinds.CleanupAfter5Minutes;
            });

        // ResourceSaver resolves the hidden delay back to its preset (30s)
        // exactly like the legacy shell's InitializePerformanceSettings.
        Assert.Equal(PerformanceOptionKinds.ModeResourceSaver, editor.SelectedPerformanceMode);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter30Seconds,
            editor.SelectedHiddenCacheCleanupDelaySeconds);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter15Minutes,
            editor.SelectedVisibleIdleCacheCleanupDelaySeconds);
        Assert.Equal(PerformanceOptionKinds.CacheBudgetSmall, editor.SelectedPerformanceCacheBudget);
        Assert.Equal(
            PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable,
            editor.SelectedHiddenCacheCleanupScope);
        Assert.True(editor.KeepCapsuleContentWarm);
        // The custom mode is only offered while selected.
        SettingsOption[] modes = [.. editor.AvailablePerformanceModeOptions];
        Assert.Equal(3, modes.Length);
        Assert.Contains(modes, option => Equals(option.Value, PerformanceOptionKinds.ModeResponsive));
    }

    [Fact]
    public async Task PresetSelection_AppliesThePresetFieldsAndPersists()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root,
            settings => settings.Settings.Performance.PerformanceMode =
                PerformanceOptionKinds.ModeResourceSaver);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        editor.SelectedPerformanceMode = PerformanceOptionKinds.ModeBalanced;

        Assert.Equal(PerformanceOptionKinds.ModeBalanced, editor.SelectedPerformanceMode);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter30Seconds,
            editor.SelectedHiddenCacheCleanupDelaySeconds);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter10Minutes,
            editor.SelectedVisibleIdleCacheCleanupDelaySeconds);
        Assert.Equal(PerformanceOptionKinds.CacheBudgetBalanced, editor.SelectedPerformanceCacheBudget);
        Assert.Equal(1, notified);
        await settings.SaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.Equal(
            PerformanceOptionKinds.ModeBalanced,
            reloaded.Settings.Performance.PerformanceMode);
    }

    [Fact]
    public void CustomDetailEdit_PersistsAndSwitchesTheModeToCustom()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(_root);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        editor.SelectedHiddenCacheCleanupDelaySeconds =
            PerformanceOptionKinds.CleanupAfter5Minutes;

        Assert.Equal(PerformanceOptionKinds.ModeCustom, editor.SelectedPerformanceMode);
        SettingsOption[] modes = [.. editor.AvailablePerformanceModeOptions];
        Assert.Equal(4, modes.Length);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter5Minutes,
            settings.Settings.Performance.HiddenCacheCleanupDelaySeconds);
        Assert.Equal(PerformanceOptionKinds.ModeCustom, settings.Settings.Performance.PerformanceMode);
        // Unchanged re-selection is skipped (no second broadcast, no write).
        int notifiedBeforeRepeat = notified;
        editor.SelectedHiddenCacheCleanupDelaySeconds =
            PerformanceOptionKinds.CleanupAfter5Minutes;
        Assert.Equal(notifiedBeforeRepeat, notified);
    }

    [Fact]
    public void BudgetAndScopeEdits_PersistThroughTheCustomPath()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root,
            settings => settings.Settings.Performance.PerformanceMode =
                PerformanceOptionKinds.ModeBalanced);

        editor.SelectedPerformanceCacheBudget = PerformanceOptionKinds.CacheBudgetLarge;
        editor.SelectedHiddenCacheCleanupScope = PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable;
        editor.SelectedVisibleIdleCacheCleanupDelaySeconds =
            PerformanceOptionKinds.CleanupAfter15Minutes;

        Assert.Equal(PerformanceOptionKinds.ModeCustom, editor.SelectedPerformanceMode);
        Assert.Equal(
            PerformanceOptionKinds.CacheBudgetLarge,
            settings.Settings.Performance.PerformanceCacheBudget);
        Assert.Equal(
            PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable,
            settings.Settings.Performance.HiddenCacheCleanupScope);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter15Minutes,
            settings.Settings.Performance.VisibleIdleCacheCleanupDelaySeconds);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10)]
    [InlineData(30)]
    public async Task VisibleIdleDelay_PersistsCustomSelection(int seconds)
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root, service => service.Settings.PerformanceMode = PerformanceOptionKinds.ModeBalanced);

        editor.SelectedVisibleIdleCacheCleanupDelaySeconds = seconds;
        await settings.SaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.Equal(PerformanceOptionKinds.ModeCustom, reloaded.Settings.PerformanceMode);
        Assert.Equal(seconds, reloaded.Settings.VisibleIdleCacheCleanupDelaySeconds);
    }

    [Fact]
    public async Task IdleTrimDelay_OffMapsToTheTrimSwitchAndKeepsThePresetMode()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root, service => service.Settings.PerformanceMode = PerformanceOptionKinds.ModeBalanced);

        Assert.True(editor.IdleWorkingSetTrimEnabled);
        Assert.Equal(PerformanceOptionKinds.CleanupAfter10Seconds, editor.SelectedIdleWorkingSetTrimDelaySeconds);

        editor.SelectedIdleWorkingSetTrimDelaySeconds = PerformanceOptionKinds.CleanupOff;
        Assert.False(settings.Settings.Performance.IdleWorkingSetTrimEnabled);
        Assert.Equal(PerformanceOptionKinds.CleanupOff, editor.SelectedIdleWorkingSetTrimDelaySeconds);

        editor.SelectedIdleWorkingSetTrimDelaySeconds = PerformanceOptionKinds.CleanupAfter5Minutes;
        Assert.True(settings.Settings.Performance.IdleWorkingSetTrimEnabled);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter5Minutes,
            settings.Settings.Performance.IdleWorkingSetTrimDelaySeconds);
        // The trim delay is not a preset field, so the mode stays Balanced.
        Assert.Equal(PerformanceOptionKinds.ModeBalanced, editor.SelectedPerformanceMode);

        await settings.SaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.True(reloaded.Settings.IdleWorkingSetTrimEnabled);
        Assert.Equal(PerformanceOptionKinds.CleanupAfter5Minutes, reloaded.Settings.IdleWorkingSetTrimDelaySeconds);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(900, 900)]
    [InlineData(-1, 10)]
    [InlineData(17, 10)]
    public void IdleTrimDelay_NormalizesToTheSharedFiniteChoices(int stored, int expected)
    {
        Assert.Equal(expected, PerformanceSettingsPolicy.NormalizeIdleWorkingSetTrimDelaySeconds(stored));
    }

    [Fact]
    public void UnknownValues_NormalizeToCanonicalOptions()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(_root);

        editor.SelectedPerformanceMode = "Nonsense";
        Assert.Equal(PerformanceOptionKinds.ModeBalanced, editor.SelectedPerformanceMode);

        editor.SelectedPerformanceCacheBudget = "Huge";
        Assert.Equal(PerformanceOptionKinds.CacheBudgetBalanced, editor.SelectedPerformanceCacheBudget);

        editor.SelectedHiddenCacheCleanupScope = "Deep";
        Assert.Equal(
            PerformanceOptionKinds.HiddenCacheCleanupScopeWarm,
            editor.SelectedHiddenCacheCleanupScope);
    }

    [Fact]
    public void DecorativeToggle_WritesTheDerivedFlagAndSwitchesToCustom()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root,
            settings => settings.Settings.Performance.PerformanceMode =
                PerformanceOptionKinds.ModeBalanced);

        // Default projection: all four switches on (legacy flags default).
        Assert.Equal(
            PassthroughLocalize("Settings.Performance.DecorativeAnimations.All"),
            editor.ContinuousDecorativeAnimationsSummaryText);

        editor.ToggleContinuousDecorativeAnimation(
            PerformanceOptionKinds.DecorativeAnimationVinylRotation);

        PerformanceSettingsSlice performance = settings.Settings.Performance;
        Assert.False(performance.EnableVinylRotationAnimations);
        Assert.False(performance.EnableContinuousDecorativeAnimations);
        // Decorative animation switches stay independent of the performance preset.
        Assert.Equal(PerformanceOptionKinds.ModeBalanced, performance.PerformanceMode);
        Assert.Equal(PerformanceOptionKinds.ModeBalanced, editor.SelectedPerformanceMode);
        Assert.True(editor.IsContinuousDecorativeAnimationSelected(
            PerformanceOptionKinds.DecorativeAnimationTextMarquee));

        // All four off renders the localized "off" summary.
        editor.ToggleContinuousDecorativeAnimation(
            PerformanceOptionKinds.DecorativeAnimationTextMarquee);
        editor.ToggleContinuousDecorativeAnimation(
            PerformanceOptionKinds.DecorativeAnimationGlanceRotation);
        editor.ToggleContinuousDecorativeAnimation(
            PerformanceOptionKinds.DecorativeAnimationCompactAmbient);
        Assert.Equal(
            PassthroughLocalize("Common.Off"),
            editor.ContinuousDecorativeAnimationsSummaryText);
        // A partial selection joins the localized display names.
        editor.ToggleContinuousDecorativeAnimation(
            PerformanceOptionKinds.DecorativeAnimationGlanceRotation);
        Assert.Contains(
            PassthroughLocalize("Settings.Performance.DecorativeAnimations.GlanceRotation"),
            editor.ContinuousDecorativeAnimationsSummaryText);
    }

    [Fact]
    public void TrimSwitches_WriteThroughTheirRespectiveCoordinators()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(
            _root,
            settings => settings.Settings.Performance.PerformanceMode =
                PerformanceOptionKinds.ModeBalanced);

        // The idle and immediate-hidden switches persist through the
        // interaction coordinator (their write owner since batch 34); the
        // quiescence switch through the performance coordinator.
        // Trim switches never switch the preset mode to custom.
        editor.IdleWorkingSetTrimEnabled = false;
        editor.ImmediateHiddenWorkingSetTrimEnabled = true;
        editor.QuiescenceWorkingSetTrimEnabled = false;

        PerformanceSettingsSlice performance = settings.Settings.Performance;
        Assert.False(performance.IdleWorkingSetTrimEnabled);
        Assert.True(performance.ImmediateHiddenWorkingSetTrimEnabled);
        Assert.False(performance.QuiescenceWorkingSetTrimEnabled);
        Assert.Equal(
            PerformanceOptionKinds.ModeBalanced,
            performance.PerformanceMode);

        // ResourceSaver keeps capsule content warm; toggling KeepCapsuleContentWarm
        // off explicitly switches the performance mode to Custom.
        editor.SelectedPerformanceMode = PerformanceOptionKinds.ModeResourceSaver;
        Assert.True(performance.KeepCapsuleContentWarm);
        Assert.True(editor.KeepCapsuleContentWarm);
        editor.KeepCapsuleContentWarm = false;
        Assert.False(performance.KeepCapsuleContentWarm);
        Assert.False(editor.KeepCapsuleContentWarm);
        Assert.Equal(PerformanceOptionKinds.ModeCustom, editor.SelectedPerformanceMode);
        editor.SelectedPerformanceMode = PerformanceOptionKinds.ModeBalanced;
        Assert.Equal(
            PerformanceOptionKinds.ModeBalanced,
            performance.PerformanceMode);
        Assert.True(performance.KeepCapsuleContentWarm);
    }

    [Fact]
    public void ExternalSync_RefreshesTheProjectionWithoutWritingBack()
    {
        (SettingsService settings, _, _, PerformanceSettingsViewModel editor) = CreateEditor(_root);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        settings.Settings.Performance.PerformanceMode = PerformanceOptionKinds.ModeCustom;
        settings.Settings.Performance.HiddenCacheCleanupDelaySeconds =
            PerformanceOptionKinds.CleanupAfter5Minutes;

        int notifiedBeforeSync = notified;
        editor.SyncPresentation();

        Assert.Equal(PerformanceOptionKinds.ModeCustom, editor.SelectedPerformanceMode);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter5Minutes,
            editor.SelectedHiddenCacheCleanupDelaySeconds);
        Assert.Equal(notifiedBeforeSync, notified);
    }

    [Fact]
    public void Options_ListCanonicalValuesWithLocalizedNames()
    {
        (_, _, _, PerformanceSettingsViewModel editor) = CreateEditor(_root);

        SettingsOption[] hiddenDelays = [.. editor.AvailableHiddenCacheCleanupDelayOptions];
        Assert.Equal(3, hiddenDelays.Length);
        Assert.Equal(PerformanceOptionKinds.CleanupAfter30Seconds, hiddenDelays[0].Value);
        Assert.Equal(
            "Settings.Performance.HiddenCleanup.30Seconds",
            hiddenDelays[0].DisplayName);

        SettingsOption[] visibleDelays =
            [.. editor.AvailableVisibleIdleCacheCleanupDelayOptions];
        Assert.Equal(new object[] { -1, 10, 30, 60, 300, 600, 900 }, visibleDelays.Select(option => option.Value));
        Assert.Equal("Settings.Performance.IdleDelay.Off", visibleDelays[0].DisplayName);
        Assert.Equal("Settings.Performance.VisibleIdleCleanup.10Seconds", visibleDelays[1].DisplayName);

        SettingsOption[] trimDelays = [.. editor.AvailableIdleWorkingSetTrimDelayOptions];
        Assert.Equal(visibleDelays.Select(option => option.Value), trimDelays.Select(option => option.Value));

        SettingsOption[] budgets = [.. editor.AvailablePerformanceCacheBudgetOptions];
        Assert.Equal(3, budgets.Length);
        Assert.Equal(PerformanceOptionKinds.CacheBudgetSmall, budgets[0].Value);

        SettingsOption[] scopes = [.. editor.AvailableHiddenCacheCleanupScopeOptions];
        Assert.Equal(2, scopes.Length);
        Assert.Equal(
            PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable,
            scopes[0].Value);

        Assert.Equal(
            PerformanceOptionKinds.SupportedDecorativeAnimationOptions,
            editor.AvailableContinuousDecorativeAnimationOptions);
    }

    [Fact]
    public void StoppedCoordinator_RefusesFurtherWrites()
    {
        (_, PerformanceSettingsCoordinator coordinator, _, PerformanceSettingsViewModel editor) =
            CreateEditor(_root);
        coordinator.Stop();

        Assert.Throws<ObjectDisposedException>(
            () => editor.SelectedHiddenCacheCleanupDelaySeconds =
                PerformanceOptionKinds.CleanupAfter5Minutes);
    }

    [Fact]
    public void PolicyConstants_AliasTheContractCanonicalValues()
    {
        Assert.Equal(PerformanceOptionKinds.ModeBalanced, PerformanceSettingsPolicy.ModeBalanced);
        Assert.Equal(
            PerformanceOptionKinds.ModeResourceSaver,
            PerformanceSettingsPolicy.ModeResourceSaver);
        Assert.Equal(PerformanceOptionKinds.ModeCustom, PerformanceSettingsPolicy.ModeCustom);
        Assert.Equal(
            PerformanceOptionKinds.CleanupAfter15Minutes,
            PerformanceSettingsPolicy.CleanupAfter15Minutes);
        Assert.Equal(
            PerformanceOptionKinds.CacheBudgetBalanced,
            PerformanceSettingsPolicy.CacheBudgetBalanced);
        Assert.Equal(
            PerformanceOptionKinds.HiddenCacheCleanupScopeWarm,
            PerformanceSettingsPolicy.HiddenCacheCleanupScopeWarm);
        Assert.Equal(
            PerformanceOptionKinds.DecorativeAnimationCompactAmbient,
            PerformanceSettingsPolicy.DecorativeAnimationCompactAmbient);
    }

    [Fact]
    public void SettingsShell_NoLongerExposesThePerformanceCompatFacade()
    {
        System.Reflection.PropertyInfo[] properties = typeof(ViewModels.SettingsViewModel)
            .GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
        string[] removed =
        [
            "SelectedPerformanceMode",
            "AvailablePerformanceModeOptions",
            "SelectedHiddenCacheCleanupDelaySeconds",
            "AvailableHiddenCacheCleanupDelayOptions",
            "SelectedVisibleIdleCacheCleanupDelaySeconds",
            "AvailableVisibleIdleCacheCleanupDelayOptions",
            "SelectedTransientWindowReleaseDelaySeconds",
            "SelectedPerformanceCacheBudget",
            "AvailablePerformanceCacheBudgetOptions",
            "SelectedHiddenCacheCleanupScope",
            "AvailableHiddenCacheCleanupScopeOptions",
            "ContinuousDecorativeAnimationsSummaryText",
            "IsContinuousDecorativeAnimationSelected",
            "GetContinuousDecorativeAnimationDisplayName",
            "ToggleContinuousDecorativeAnimation",
            "AvailableContinuousDecorativeAnimationOptions",
            "IdleWorkingSetTrimEnabled",
            "ImmediateHiddenWorkingSetTrimEnabled",
            "QuiescenceWorkingSetTrimEnabled",
            "KeepCapsuleContentWarm",
            "SelectedAttachmentStorageMode",
            "AvailableAttachmentStorageModeOptions"
        ];
        foreach (string name in removed)
        {
            Assert.DoesNotContain(properties, property => property.Name == name);
        }
    }



    [Fact]
    public void AttachmentCombo_SurfaceLivesOnTheFeatureWidgetsEditor()
    {
        var settings = new SettingsService(_root);
        var coordinator = new FeatureWidgetsSettingsCoordinator(settings);
        var editor = new DeskBox.Features.FeatureWidgets.FeatureWidgetsSettingsViewModel(
            coordinator, PassthroughLocalize);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        Assert.Equal(AttachmentStorageModes.Link, editor.AttachmentStorageMode);
        SettingsOption[] options = [.. editor.AvailableAttachmentStorageModeOptions];
        Assert.Equal(2, options.Length);
        Assert.Equal(AttachmentStorageModes.Link, options[0].Value);
        Assert.Equal(AttachmentStorageModes.Copy, options[1].Value);

        editor.AttachmentStorageMode = AttachmentStorageModes.Copy;
        Assert.Equal(
            AttachmentStorageModes.Copy,
            settings.Settings.QuickCapture.AttachmentStorageMode);
        Assert.Equal(AttachmentStorageModes.Copy, coordinator.ReadAttachmentStorageMode());
        Assert.Equal(1, notified);

        // Unknown values normalize to Link and persist (one more broadcast).
        int notifiedBeforeRepeat = notified;
        editor.AttachmentStorageMode = "nonsense";
        Assert.Equal(AttachmentStorageModes.Link, editor.AttachmentStorageMode);
        Assert.Equal(notifiedBeforeRepeat + 1, notified);

        // External sync re-projects without writing back.
        settings.Settings.QuickCapture.AttachmentStorageMode = AttachmentStorageModes.Copy;
        editor.SyncPresentation();
        Assert.Equal(AttachmentStorageModes.Copy, editor.AttachmentStorageMode);
    }

}

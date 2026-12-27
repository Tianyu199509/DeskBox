using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Services;

public sealed partial class DesktopAutoOrganizationWatcher
{
    private sealed record Activation(long Id, DateTimeOffset? Configured, DateTimeOffset Since);
    private sealed record Sources(Activation? Personal, Activation? Public, Activation? Updater)
    {
        public Activation? For(bool shared) => shared ? Public : Personal;
    }

    private volatile Sources _sources = new(null, null, null);
    private long _nextActivation;

    private bool IsPublicAutoActive => IsGeneralAutoOrganizationActive &&
        _settingsService.Settings.DesktopOrganization.DesktopAutoOrganizePublicShortcuts;

    private bool UpdateSourceSettings()
    {
        var organization = _settingsService.Settings.DesktopOrganization;
        var before = _sources;
        DateTimeOffset now = _utcNow();
        Activation? Activate(Activation? previous, bool enabled, DateTimeOffset? configured)
        {
            if (!enabled) return null;
            return previous is not null && previous.Configured == configured
                ? previous : new(Interlocked.Increment(ref _nextActivation), configured, configured ?? now);
        }

        var after = new Sources(
            Activate(before.Personal, IsGeneralAutoOrganizationActive && organization.DesktopAutoOrganizePersonal,
                organization.DesktopAutoOrganizationBaselineUtc),
            Activate(before.Public, IsPublicAutoActive, organization.DesktopPublicShortcutsBaselineUtc),
            Activate(before.Updater, IsShortcutAutoUpdateActive, organization.DesktopShortcutAutoUpdateBaselineUtc));
        _sources = after;
        return after != before;
    }

    private bool CanAutoOrganize(bool shared, DesktopAutoOrganizationWorkItem work) =>
        IsGeneralAutoOrganizationActive &&
        (shared ? IsPublicAutoActive : _settingsService.Settings.DesktopOrganization.DesktopAutoOrganizePersonal) &&
        _sources.For(shared)?.Id == work.Observation.Organize;

    private DesktopObservation ObserveLive(string path, bool arrival)
    {
        var sources = _sources;
        bool shortcut = DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(path);
        bool shared = IsUnderPublicDesktop(path);
        return new(arrival && (!shared || shortcut) ? sources.For(shared)?.Id ?? 0 : 0,
            shortcut ? sources.Updater?.Id ?? 0 : 0);
    }

    private DesktopObservation ObserveAtActivation(string path, Sources? before)
    {
        var sources = _sources;
        bool shared = IsUnderPublicDesktop(path);
        Activation? source = sources.For(shared);
        Activation? updater = sources.Updater;
        DateTime created = File.GetCreationTimeUtc(path);
        bool arrived = source is not null && source != before?.For(shared) && created > source.Since.UtcDateTime;
        bool checkMatch = updater is not null && DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(path) &&
            (arrived || updater != before?.Updater && (created > updater.Since.UtcDateTime ||
                File.GetLastWriteTimeUtc(path) > updater.Since.UtcDateTime));
        return new(arrived ? source!.Id : 0, checkMatch ? updater!.Id : 0);
    }
}

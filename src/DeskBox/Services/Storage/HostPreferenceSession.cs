using DeskBox.Models;

namespace DeskBox.Services;

// One session per SettingsService, accessed under that service's graph lock.
// The resident tracks local choices separately from its last durable snapshot.
// The mirror tracks its acknowledged baseline and at most one in-flight edit.
// Nothing here is written to settings.json or shared across process restarts.
internal sealed class HostPreferenceSession
{
    private Guid _revision = Guid.NewGuid();
    private HostPreferenceVersions _versions;
    private SettingsHostPreferences? _resident;
    private SettingsHostPreferences? _lastLocal;
    private SettingsHostPreferences? _baseline;
    private (HostPreferenceCommit Commit, SettingsHostEdits Edits)? _pending;

    internal bool NeedsConfirmation => _pending.HasValue;
    internal bool Negotiated => _baseline.HasValue && _revision != Guid.Empty;
    internal HostPreferenceVersions Versions => _versions;

    internal bool MustKeepDraft(AppSettings settings, bool failed) =>
        NeedsConfirmation || (failed && _baseline is { } before && SettingsHostPreferences.Read(settings) != before);

    internal void Adopt(SettingsHostPreferences preferences, Guid revision, HostPreferenceVersions versions)
    {
        _baseline = preferences;
        _revision = revision;
        _versions = versions;
        _pending = null;
    }

    internal void InitializeMirror(AppSettings settings) => _baseline ??= SettingsHostPreferences.Read(settings);

    internal bool TryReloadMirror(AppSettings settings, SettingsHostPreferences? initial,
        (Guid Revision, HostPreferenceStatus State)? observed)
    {
        if (!_baseline.HasValue) return true;
        var choices = SettingsHostPreferences.Read(settings);
        if (observed is { } latest)
        {
            // Never combine disk values with clocks from another save or
            // resident, or treat a reload as an acknowledgement of a draft.
            if (NeedsConfirmation || _revision != latest.Revision || choices != latest.State.Choices ||
                (initial != _baseline && initial != choices)) return false;
            _versions = latest.State.Versions;
        }
        _baseline = choices;
        return true;
    }

    // A resume followed by a pause can produce just one unchanged disk
    // snapshot. Record both edits while the graph is locked. The settings
    // host learns its clocks only from the resident's acknowledgements.
    internal void ObserveLocal(AppSettings settings)
    {
        if (!_baseline.HasValue) ObserveLocal(SettingsHostPreferences.Read(settings));
    }

    private void ObserveLocal(SettingsHostPreferences current)
    {
        if (_lastLocal is { } previous) _versions = _versions.Observe(previous, current);
        _lastLocal = current;
    }

    internal void ObserveSaved(SettingsHostPreferences saved, AppSettings current)
    {
        // Older writes can complete after a new user edit. Only the durable
        // baseline follows the encoded payload. Local clocks follow live edits.
        ObserveLocal(current);
        _resident = saved;
    }

    internal bool CanAccept(HostPreferenceCommit? commit, SettingsHostEdits? edits) =>
        commit is null || (commit.Value.Previous == _revision && edits?.HasCurrentOrigins(_versions) == true);

    internal void Advance(HostPreferenceCommit? commit, AppSettings published)
    {
        _revision = commit?.Next ?? Guid.NewGuid();
        // Publishing the accepted proposal is not another resident edit.
        _lastLocal = SettingsHostPreferences.Read(published);
    }

    internal string? Describe(long id, SettingsHostPreferences current, bool requireStable)
    {
        var durable = _resident ?? current;
        if (requireStable && durable != current) return null;
        return HostPreferenceCommit.Describe(id, _revision, new(_versions, durable));
    }

    private SettingsHostEdits? Changes(SettingsHostPreferences current) =>
        _baseline is { } before && current != before ? new(before, current, _versions) : null;

    internal string Snapshot(string json, SettingsHostPreferences current)
    {
        if (_baseline.HasValue) return Changes(current)?.Attach(json) ?? json;
        _resident ??= current;
        ObserveLocal(current);
        return HostPreferenceCommit.IncludeRevision(json, _revision, _versions);
    }

    internal (string Body, HostPreferenceCommit? Commit) BeginWrite(string json, SettingsHostPreferences current)
    {
        if (NeedsConfirmation) throw new InvalidOperationException("Previous settings write is still unconfirmed.");
        if (Changes(current) is not { } edits) return (json, null);
        if (!Negotiated) throw new InvalidOperationException("The resident writer does not support protected preferences.");
        var commit = new HostPreferenceCommit(_revision, Guid.NewGuid());
        var body = commit.Frame(edits.Attach(json));
        _pending = (commit, edits);
        return (body, commit);
    }

    // Resolve only the two endpoints of the attempted write. A restart or
    // another writer's revision retains the draft for explicit reconciliation.
    internal SettingsHostPreferences? Confirm(Guid revision, HostPreferenceStatus observed, AppSettings settings)
    {
        if (_pending is not { } pending || _revision != pending.Commit.Previous ||
            _baseline != pending.Edits.Before) return null;
        bool applied = revision == pending.Commit.Next;
        if (!applied && revision != pending.Commit.Previous) return null;

        // Both a receipt and a later status read report the actual durable
        // values. Keep edits made after the attempt, including a reversal.
        var draft = SettingsHostPreferences.Read(settings);
        if (!pending.Edits.CanRebaseDraft(draft, observed)) return null;
        var local = new SettingsHostEdits(applied ? pending.Edits.After :
            pending.Edits.BaselineAfterRefusal(draft, _versions, observed.Versions), draft);
        if (!local.Matches(observed.Choices)) return null;
        SettingsHostEdits.PreserveCurrentChoices(observed.Choices, settings, local, staged: null);
        Adopt(observed.Choices, revision, observed.Versions);
        return observed.Choices;
    }
}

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
    private bool _searchReloadPending;
    private SettingsHostPreferences? _resident;
    private SettingsHostPreferences? _lastLocal;
    private SettingsHostPreferences? _baseline;
    private PendingWrite? _pending;

    // A widget may have won the first request. If the user toggles a
    // setting twice while waiting, comparing the final draft to the sent
    // value would mistake that later choice for an untouched control.
    private readonly record struct PendingWrite(HostPreferenceCommit Commit, SettingsHostEdits Edits,
        bool PrivacyEdited = false, bool DetailsEdited = false, bool HeaderEdited = false)
    {
        internal PendingWrite Observe(SearchSettingsSlice search) => this with
        {
            PrivacyEdited = PrivacyEdited || search.SearchDesktopPrivacyMask != Edits.After.PrivacyMask,
            DetailsEdited = DetailsEdited || search.SearchShowDetailsPane != Edits.After.DetailsPane,
            HeaderEdited = HeaderEdited || search.SearchShowSortHeader != Edits.After.SortHeader
        };

        // Keep a post-send edit as a draft against the actual receipt.
        // The next commit will still check for intervening resident edits.
        internal SettingsHostPreferences Rebase(SettingsHostPreferences origin, SettingsHostPreferences durable) =>
            origin with
            {
                PrivacyMask = PrivacyEdited ? durable.PrivacyMask : origin.PrivacyMask,
                DetailsPane = DetailsEdited ? durable.DetailsPane : origin.DetailsPane,
                SortHeader = HeaderEdited ? durable.SortHeader : origin.SortHeader
            };
    }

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

    internal void InitializeMirror(AppSettings settings)
    {
        // A local baseline alone is not a handshake with a resident writer.
        if (!_baseline.HasValue) Adopt(SettingsHostPreferences.Read(settings), Guid.Empty, default);
    }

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
        else if (_pending is { } pending) _pending = pending.Observe(settings.Search);
    }

    private void ObserveLocal(SettingsHostPreferences current)
    {
        if (_lastLocal is { } previous)
        {
            var next = _versions.Observe(previous, current);
            _searchReloadPending |= next.PrivacyMask != _versions.PrivacyMask ||
                next.DetailsPane != _versions.DetailsPane || next.SortHeader != _versions.SortHeader;
            _versions = next;
        }
        _lastLocal = current;
    }

    // Two clicks can restore the original bytes while advancing the clock.
    // Notify once the live choices are durable, including on a skipped write.
    // A save overtaken by another edit leaves the notification pending.
    internal bool TakeSearchReload()
    {
        if (!_searchReloadPending || _resident != _lastLocal) return false;
        _searchReloadPending = false;
        return true;
    }

    internal void ObserveSaved(SettingsHostPreferences saved, AppSettings current)
    {
        // Older writes can complete after a new user edit. Only the durable
        // baseline follows the encoded payload. Local clocks follow live edits.
        ObserveLocal(current);
        _resident = saved;
    }

    internal bool CanAccept(HostPreferenceCommit? commit, SettingsHostEdits? edits) =>
        commit is null
            ? edits?.HasCurrentSearchOrigins(_versions) != false
            : commit.Value.Previous == _revision && edits?.HasCurrentOrigins(_versions) == true;

    internal void Advance(HostPreferenceCommit? commit, AppSettings published)
    {
        _revision = commit?.Next ?? Guid.NewGuid();
        // Publishing the accepted proposal is not another resident edit.
        _lastLocal = SettingsHostPreferences.Read(published);
    }

    internal string? Describe(long id, SettingsHostPreferences current, bool requireStable)
    {
        var durable = _resident ?? current;
        if (requireStable && durable != current)
        {
            // Zero is a disk reload and must agree on every field. A retry
            // immediately submits another write, which merges the latest
            // widget switches. It can confirm the last durable receipt while
            // their debounce is pending, but never an unsettled permission.
            if (id <= 0 || (durable with
                {
                    PrivacyMask = current.PrivacyMask,
                    DetailsPane = current.DetailsPane,
                    SortHeader = current.SortHeader
                }) != current) return null;
        }
        return HostPreferenceCommit.Describe(id, _revision, new(_versions, durable));
    }

    internal string Snapshot(string json, SettingsHostPreferences current)
    {
        if (_baseline is { } before)
            return before == current ? json : new SettingsHostEdits(before, current, _versions).Attach(json);
        _resident ??= current;
        ObserveLocal(current);
        return HostPreferenceCommit.IncludeRevision(json, _revision, _versions);
    }

    internal (string Body, HostPreferenceCommit? Commit) BeginWrite(string json, SettingsHostPreferences current)
    {
        if (NeedsConfirmation) throw new InvalidOperationException("Previous settings write is still unconfirmed.");
        if (_baseline is not { } before) return (json, null);
        if (!Negotiated)
        {
            if (before == current) return (json, null);
            throw new InvalidOperationException("The resident writer does not support protected preferences.");
        }
        // Even a theme-only save can overlap a widget click and a subsequent
        // host edit. Its receipt supplies the clocks that the next edit needs.
        var edits = new SettingsHostEdits(before, current, _versions);
        var commit = new HostPreferenceCommit(_revision, Guid.NewGuid());
        var body = commit.Frame(edits.Attach(json));
        _pending = new(commit, edits);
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
        var origin = applied ? pending.Edits.After :
            pending.Edits.BaselineAfterRefusal(draft, _versions, observed.Versions);
        var local = new SettingsHostEdits(pending.Rebase(origin, observed.Choices), draft);
        if (!local.Matches(observed.Choices)) return null;
        SettingsHostEdits.PreserveCurrentChoices(observed.Choices, settings, local, staged: null);
        Adopt(observed.Choices, revision, observed.Versions);
        return observed.Choices;
    }
}

using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Immutable deep-copied workspace state used by the Studio candidate tracker for best-candidate rollback.
/// </summary>
internal sealed record StudioWorkspaceSnapshot(
    JsonObject? Manifest,
    string? LogicJs,
    CustomWidgetLocaleCatalog? Locales,
    bool DeleteScript,
    string? ExtractedInlineSampleDataJson,
    string? LastSubtreeGraftNote,
    IReadOnlyList<StudioMutationRecord> Mutations);

public sealed partial class StudioWorkspaceEngine
{
    /// <summary>
    /// Captures a deep snapshot of all mutable workspace state (manifest DOM, script, locales, delete flag,
    /// extracted sample data and the mutation journal) for exact restoration via <see cref="RestoreSnapshot"/>.
    /// </summary>
    internal StudioWorkspaceSnapshot CaptureSnapshot() =>
        new(
            _manifestRoot?.DeepClone() as JsonObject,
            _logicJs,
            _locales,
            _deleteScript,
            ExtractedInlineSampleDataJson,
            LastSubtreeGraftNote,
            _mutations.ToArray());

    /// <summary>Restores state captured by <see cref="CaptureSnapshot"/>; the snapshot stays reusable.</summary>
    internal void RestoreSnapshot(StudioWorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _manifestRoot = snapshot.Manifest?.DeepClone() as JsonObject;
        _logicJs = snapshot.LogicJs;
        _locales = snapshot.Locales;
        _deleteScript = snapshot.DeleteScript;
        ExtractedInlineSampleDataJson = snapshot.ExtractedInlineSampleDataJson;
        LastSubtreeGraftNote = snapshot.LastSubtreeGraftNote;
        _mutations.Clear();
        _mutations.AddRange(snapshot.Mutations);
    }
}

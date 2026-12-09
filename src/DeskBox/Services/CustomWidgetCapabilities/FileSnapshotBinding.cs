using System.Security.Cryptography;
using System.Text;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

// Retain a structured file snapshot only for the same resolved file and mapping.
// Store the fingerprint with the VM state so reloads cannot make old output look current.
internal sealed record FileSnapshotBinding(string Slot, string Fingerprint)
{
    private const string StateOwner = "fileSnapshotOwner.state.";
    private const string CollectionOwner = "fileSnapshotOwner.collection.";
    private string BindingKey => $"fileSnapshotBinding.{Slot}";

    internal static FileSnapshotBinding Create(CustomWidgetSourceSpec spec, string raw, int index)
    {
        var key = new StringBuilder();
        void Add(string? value) => key.Append(value?.Length ?? -1).Append(':').Append(value);
        void Map(IReadOnlyDictionary<string, string>? map)
        {
            Add(map?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (map is null) return;
            foreach (var pair in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Add(pair.Key);
                Add(pair.Value);
            }
        }
        string expanded = CustomWidgetOnboardingHelper.ExpandUserProfilePlaceholder(Environment.ExpandEnvironmentVariables(raw));
        try { Add(Path.GetFullPath(expanded)); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { Add(raw); }
        Add(spec.ItemsPath);
        Add(spec.TargetCollection);
        Add(spec.MaxItems.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Map(spec.FieldMap);
        Map(spec.StateMap);
        return new(spec.Id is { Length: > 0 } id ? "id:" + id : $"index:{index}",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()))));
    }

    private static string StateKey(string key) =>
        key.StartsWith("state.", StringComparison.OrdinalIgnoreCase) ? key[6..] : key;

    internal void InvalidateChangedSource(CustomWidgetViewModel vm, CustomWidgetSourceSpec spec, string successKey)
    {
        var state = vm.StateInternal;
        if (state.TryGetValue(BindingKey, out string? previous) && previous == Fingerprint) return;
        string legacySuccessKey = $"sourceLastSuccessAt.{spec.Type}";
        bool lastAnonymousSource = previous is null && string.IsNullOrWhiteSpace(spec.Id) &&
            state.ContainsKey(legacySuccessKey) && vm.ManifestInternal.Sources.Count(s =>
                s.Type == spec.Type && string.IsNullOrWhiteSpace(s.Id)) == 1;
        if (previous is null && !lastAnonymousSource && !state.ContainsKey(successKey)) return;
        if (lastAnonymousSource) successKey = legacySuccessKey;

        // Older saved states have a success time but no ownership receipt.
        // Only discard outputs that the manifest attributes to this source alone.
        bool OtherPossibleWriter(CustomWidgetSourceSpec other, bool hasReceipt) =>
            !ReferenceEquals(other, spec) &&
            (!hasReceipt || !string.Equals(other.Type, "fileText", StringComparison.OrdinalIgnoreCase));
        bool SharedState(string key, bool hasReceipt = false) => vm.ManifestInternal.Sources.Any(other =>
            OtherPossibleWriter(other, hasReceipt) && other.StateMap?.Keys.Any(k => StateKey(k) == key) == true);
        bool SharedCollection(string name, bool hasReceipt = false) => vm.ManifestInternal.Sources.Any(other =>
            OtherPossibleWriter(other, hasReceipt) && other.TargetCollection == name);

        foreach (string marker in state.Keys.Where(k => k.StartsWith(StateOwner, StringComparison.Ordinal) ||
                     k.StartsWith(CollectionOwner, StringComparison.Ordinal)).ToArray())
        {
            if (state[marker] != Slot) continue;
            if (marker.StartsWith(StateOwner, StringComparison.Ordinal))
            {
                string key = marker[StateOwner.Length..];
                if (!SharedState(key, hasReceipt: true)) state.Remove(key);
            }
            else
            {
                string name = marker[CollectionOwner.Length..];
                if (!SharedCollection(name, hasReceipt: true)) vm.CollectionsInternal.Remove(name);
            }
            state.Remove(marker);
        }
        if (previous is null)
        {
            if (spec.StateMap is not null)
                foreach (string key in spec.StateMap.Keys.Select(StateKey))
                    if (!SharedState(key) && !state.ContainsKey(StateOwner + key)) state.Remove(key);
            if (spec.TargetCollection is { Length: > 0 } name && !SharedCollection(name) &&
                !state.ContainsKey(CollectionOwner + name)) vm.CollectionsInternal.Remove(name);
        }
        if (state.TryGetValue(successKey, out var oldTime) && state.TryGetValue("sourceLastSuccessAt", out var sharedTime) && oldTime == sharedTime)
            state.Remove("sourceLastSuccessAt");
        state.Remove(successKey);
        state.Remove(BindingKey);
        if (!string.IsNullOrWhiteSpace(spec.Id))
        {
            state.Remove($"fileText.{spec.Id}");
            state.Remove($"fileLineCount.{spec.Id}");
        }
        if (state.TryGetValue("fileTextOwner", out var owner) ? owner == Slot :
            vm.ManifestInternal.Sources.Count(s => s.Type == spec.Type) == 1)
        {
            state.Remove("fileText");
            state.Remove("fileLineCount");
            state.Remove("fileTextOwner");
        }
    }

    internal void Remember(CustomWidgetViewModel vm, CustomWidgetSourceSpec spec)
    {
        var state = vm.StateInternal;
        state[BindingKey] = Fingerprint;
        state["fileTextOwner"] = Slot;
        if (spec.StateMap is not null)
            foreach (string key in spec.StateMap.Keys) state[StateOwner + StateKey(key)] = Slot;
        if (spec.TargetCollection is { Length: > 0 } name) state[CollectionOwner + name] = Slot;
    }
}

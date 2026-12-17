using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class CustomWidgetViewModel
{
    internal sealed record TableUndo(string Name, List<CustomWidgetRecord> Previous, long Revision);

    private bool _savingTable;
    internal int TableCapacity(string name) =>
        CustomWidgetTableValidation.CanWrite(_manifest, name)
            ? Math.Max(0, _manifest.Collections[name].MaxItems - (_collections.GetValueOrDefault(name)?.Count ?? 0))
            : 0;

    // Copy on write. An open editor must not overwrite an incoming MCP update or another edit.
    internal async Task<TableUndo?> CommitTableAsync(string name, IReadOnlyList<CustomWidgetRecord> records,
        CustomWidgetRecord? original = null, TableUndo? undo = null)
    {
        if (_isDisposed || _savingTable || !CustomWidgetTableValidation.CanWrite(_manifest, name)) return null;
        List<CustomWidgetRecord> before = _collections.GetValueOrDefault(name) ?? [];
        var next = new List<CustomWidgetRecord>(before);
        if (undo is not null)
        {
            if (undo.Name != name || _collectionsMutationVersion != undo.Revision) return null;
            next = undo.Previous;
        }
        else if (original is not null)
        {
            if (records.Count != 1 || records[0].Id != original.Id) return null;
            int index = next.FindIndex(r => r.Id == original.Id);
            if (index < 0 || next[index].EffectiveUpdatedAtUtcTicks != original.EffectiveUpdatedAtUtcTicks ||
                next.Count(r => r.Id == original.Id) > 1 ||
                !SameTableFields(next[index], original)) return null;
            records[0].UpdatedAtUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
            next[index] = records[0];
        }
        else
        {
            if (records.Count == 0 || records.Count > TableCapacity(name)) return null;
            var ids = before.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            if (records.Any(r => !ids.Add(r.Id))) return null;
            if (_manifest.Collections[name].Sort == "oldestFirst") next.AddRange(records);
            else next.InsertRange(0, records);
        }

        _savingTable = true;
        _collections[name] = next;
        BumpCollectionsVersion();
        long revision = _collectionsMutationVersion;
        try
        {
            await PersistStoreAsync();
            return new(name, before, revision);
        }
        catch
        {
            if (revision == _collectionsMutationVersion && ReferenceEquals(next, _collections.GetValueOrDefault(name)))
            {
                _collections[name] = before;
                BumpCollectionsVersion();
            }
            return null;
        }
        finally
        {
            _savingTable = false;
            if (!_isDisposed)
            {
                RefreshCapsuleProjection(bumpLiveState: true);
                NotifyMetricsRefreshed();
            }
        }
    }

    private static bool SameTableFields(CustomWidgetRecord current, CustomWidgetRecord original) =>
        current.FieldsJson.Count == original.FieldsJson.Count &&
        original.FieldsJson.All(pair => current.FieldsJson.TryGetValue(pair.Key, out var val) &&
            val.GetRawText() == pair.Value.GetRawText());
}

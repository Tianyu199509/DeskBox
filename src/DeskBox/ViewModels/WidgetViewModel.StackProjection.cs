using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    // Keep only an identifier across visits. Do not retain the old tree,
    // file objects or a popover window to restore an inline expansion.
    private string? _rootInlineStack;

    private void EnterStackScope(bool leavingRoot)
    {
        if (leavingRoot) _rootInlineStack = _expandedStackKey;
        _expandedStackKey = IsAtMappedRoot && !UsesStackPopover ? _rootInlineStack : null;
        if (IsAtMappedRoot) _rootInlineStack = null;
        _stackItems.Clear();
    }

    // A null projection means the directory source is already in display order.
    // Stack commands still work in that state, including creating the first stack.
    private List<WidgetItem>? BuildStackProjection()
    {
        if (Items.Count == 0) return null;
        bool automatic = AutoStacking;
        var order = GetActiveFolderDisplayOrder();
        var assignments = ResolveStackAssignments(automatic);
        // Historical category positions stay in metadata for downgrade.
        // They have no meaning once a child only displays loose files.
        if (!automatic && assignments is null &&
            !order.Any(key => key.StartsWith(LooseItemOrderKeyPrefix, StringComparison.Ordinal)))
            return null;

        var top = automatic ? new List<WidgetItem>() : new List<WidgetItem>(Items.Count);
        void Emit(WidgetStackGroup group)
        {
            if (!group.CanStack || group.Items.Count < (group.ForceStack ? 2 : FileStackThreshold) ||
                _disabledStacks.Contains(group.EffectiveKey))
            {
                top.AddRange(group.Items);
                return;
            }

            top.Add(CreateStackItem(group, group.EffectiveKey == _expandedStackKey));
        }

        void EmitManual(WidgetItem item)
        {
            if (assignments is null || !assignments.Owners.TryGetValue(item, out string? key))
            {
                top.Add(item);
                return;
            }
            // Place a manual stack at the first member encountered, preserving
            // the user's stored order inside the stack.
            if (key.StartsWith(ManualStackKeyPrefix, StringComparison.Ordinal) &&
                assignments.Groups.Remove(key, out var members))
                Emit(CreateForcedStackGroup(key, members));
        }

        if (!automatic)
        {
            foreach (var item in Items) EmitManual(item);
        }
        else
        {
            var groups = WidgetStackGroupingService.Group(Items, FileStackGroupBy,
                orderBy: FileStackOrderBy, customRules: _settingsService.Settings.FileWidget.FileStackCustomRules,
                unmatchedBehavior: _settingsService.Settings.FileWidget.FileStackUnmatchedBehavior);
            foreach (var group in groups)
            {
                if (assignments is null)
                {
                    Emit(group);
                    continue;
                }
                if (!group.CanStack)
                {
                    foreach (var item in group.Items) EmitManual(item);
                    continue;
                }

                // A legacy automatic stack can have explicitly assigned files.
                // Never adopt a real directory through such an override.
                var loose = group.Items.Where(item => !assignments.Owners.ContainsKey(item)).ToList();
                bool forced = assignments.Groups.Remove(group.EffectiveKey, out var added);
                if (added is not null) loose.AddRange(added);
                if (loose.Count != 0) Emit(group with { Items = loose, ForceStack = forced });
                foreach (var item in group.Items)
                    if (assignments.Owners.ContainsKey(item)) EmitManual(item);
            }
            if (assignments is not null)
                foreach (var (key, members) in assignments.Groups)
                    Emit(CreateForcedStackGroup(key, members));
        }

        if (order.Count != 0) top = ApplyDisplayOrder(top, order);
        if (_expandedStackKey is null) return top;
        int index = top.FindIndex(item => item is WidgetStackItem { IsExpanded: true });
        if (index >= 0)
        {
            var members = ((WidgetStackItem)top[index]).Members;
            foreach (var member in members) member.IsStackChild = true;
            top.InsertRange(index + 1, members);
        }
        return top;
    }

    private sealed class StackAssignments
    {
        internal readonly Dictionary<WidgetItem, string> Owners = [];
        internal readonly Dictionary<string, List<WidgetItem>> Groups = new(StringComparer.Ordinal);
    }

    private StackAssignments? ResolveStackAssignments(bool automatic)
    {
        if (_stackMemberOverrides.Count == 0) return null;

        // Index only configured member paths. No dictionary of all directory
        // entries is retained just because a different folder has a stack.
        var requested = new Dictionary<string, WidgetItem?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, paths) in _stackMemberOverrides)
        {
            if (!automatic && !key.StartsWith(ManualStackKeyPrefix, StringComparison.Ordinal)) continue;
            foreach (var path in paths) requested.TryAdd(NormalizeStackMemberPath(path), null);
        }
        if (requested.Count == 0) return null;
        foreach (var item in Items)
            if (requested.TryGetValue(item.Path, out var previous) && previous is null)
                requested[item.Path] = item;

        StackAssignments? result = null;
        foreach (var (key, paths) in _stackMemberOverrides)
        {
            bool manual = key.StartsWith(ManualStackKeyPrefix, StringComparison.Ordinal);
            if (!manual && !automatic) continue;
            List<WidgetItem>? members = null;
            foreach (var path in paths)
            {
                if (!requested.TryGetValue(NormalizeStackMemberPath(path), out var item) || item is null ||
                    (!manual && item.IsFolder)) continue;
                result ??= new StackAssignments();
                if (result.Owners.TryAdd(item, key)) (members ??= []).Add(item);
            }
            if (members is not null) result!.Groups.Add(key, members);
        }
        return result;
    }

    private static List<WidgetItem> ApplyDisplayOrder(
        List<WidgetItem> items, IReadOnlyList<string> order)
    {
        var positions = new Dictionary<string, int>(items.Count, StringComparer.Ordinal);
        for (int i = 0; i < items.Count; ++i)
            positions.TryAdd(GetDisplayUnitOrderKey(items[i]), i);
        var ordered = new List<WidgetItem>(items.Count);
        var used = new bool[items.Count];
        foreach (string key in order)
        {
            if (!positions.Remove(key, out int index)) continue;
            ordered.Add(items[index]);
            used[index] = true;
        }
        for (int i = 0; i < items.Count; ++i)
            if (!used[i]) ordered.Add(items[i]);
        return ordered;
    }
}

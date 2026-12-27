using System.Globalization;
using System.Text.Json;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Only attached to a disposable preview VM. All effects outside this state are denied.</summary>
internal sealed class WidgetPreviewRuntime
{
    internal WidgetPreviewFixtures? Fixtures { get; init; }
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.Now;
    internal string? Blocked { get; private set; }
    internal int ActionCount { get; private set; }
    internal List<string> Actions { get; } = [];
    internal Dictionary<(string Table,string Field),(string Value,System.Globalization.CultureInfo Culture)> VisibleTotals {get;}=new();
    internal HashSet<string> IsolatedVisuals { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> SuppressedEffects { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> SkippedVisuals { get; } = new(StringComparer.Ordinal);

    // Detached trials render a declared popover in the existing offscreen frame. They
    // never signal a window or allow an arbitrary element to become a new root.
    internal string? ActivePopover { get; private set; }
    private string? _lastPopover;
    private int _popoverSequence;

    internal void Navigate(CustomWidgetManifest manifest, string mode, string id)
    {
        bool same = string.Equals(id, ActivePopover, StringComparison.OrdinalIgnoreCase);
        bool closing = mode == "close";
        var popup = manifest.Popovers.FirstOrDefault(p =>
            string.Equals(p.PopoverId ?? p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (popup is null && !(closing && id == "*"))
        {
            Blocked ??= "unknown_popover";
            return;
        }
        _lastPopover = id;
        _popoverSequence++;
        if (closing)
        {
            if (same || id == "*") ActivePopover = null;
        }
        else ActivePopover = mode == "toggle" && same ? null : popup!.PopoverId ?? popup.Id;
    }

    internal bool Check(string type, bool executing = true)
    {
        if (Blocked is not null) return false;
        if (executing && ++ActionCount > 160)
        {
            Blocked = "action_budget";
            return false;
        }
        if (type.Trim().ToLowerInvariant() is not ("state.set" or "state.toggle" or "state.increment"
            or "collection.prepend" or "collection.append" or "collection.remove" or "collection.update"
            or "collection.reorder" or "collection.clear" or "script.run" or "timer.toggle" or "timer.reset"
            or "pomodoro.toggle" or "pomodoro.reset" or "pomodoro.extend" or "pomodoro.skip"
            or "pomodoro.setphase" or "pomodoro.cyclephase" or "pomodoro.sedentaryconfirm" or "pomodoro.sedentarysnooze"
            or "countdown.pin" or "countdown.delete" or "countdown.upsert"
            or "popover.open" or "popover.close" or "popover.toggle"))
        {
            Blocked = type;
            return false;
        }
        if (executing && Actions.Count < 32) Actions.Add(type);
        return true;
    }

    internal void CheckDispatched(IReadOnlyList<CustomWidgetActionSpec>? actions, bool suppressPreviewSideEffects = false)
    {
        if (actions is null) return;
        foreach (var item in actions)
        {
            // The script dispatcher already filters these terminal feedback actions. Keep
            // the local result testable without ever granting delivery or chaining permission.
            if (suppressPreviewSideEffects && item.Type is "audio.cue" or "toast.show" or "reminder.notify"
                && item.Then is not { Count: > 0 })
            {
                SuppressedEffects.Add(item.Type);
                continue;
            }
            if (!Check(item.Type, executing: false)) return;
            CheckDispatched(item.Then, suppressPreviewSideEffects);
        }
    }

    // A JSON number denotes a value. A string (e.g. an identifier or formatted label)
    // still requires an exact match, including leading zeros and significant spaces.
    internal static bool SameValue(string actual,string expected,bool numeric) =>
        actual==expected || numeric && decimal.TryParse(expected,NumberStyles.Float,CultureInfo.InvariantCulture,out var wanted) &&
        decimal.TryParse(actual,NumberStyles.Float,CultureInfo.InvariantCulture,out var found) && wanted==found;

    internal static string? CheckState(PreviewStep step, CustomWidgetViewModel vm)
    {
        var args = step.Args;
        if (args.TryGetProperty("collection", out var name))
        {
            string key = name.GetString()!;
            if (!vm.Manifest.Collections.ContainsKey(key) && !vm.CollectionsInternal.ContainsKey(key)) return "missing_collection";
            if (args.TryGetProperty("index", out var index))
            {
                var record = vm.CollectionsInternal.GetValueOrDefault(key)?.Where(x => !x.IsDeleted).ElementAtOrDefault(index.GetInt32());
                string field = args.GetProperty("field").GetString()!;
                if (record is null || (field != "id" && !record.Fields.ContainsKey(field))) return "missing_record_field";
                return record.GetField(field) == step.Value ? null : "record_field_mismatch";
            }
            int actual = vm.CollectionsInternal.GetValueOrDefault(key)?.Count(x => !x.IsDeleted) ?? 0;
            return args.GetProperty("count").GetInt32() == actual ? null : $"collection_count:{actual}";
        }
        if (args.TryGetProperty("state", out var state))
        {
            string key=state.GetString()!;
            string? actual=key.IndexOfAny(['.', '['])>=0
                ? CustomWidgetScriptEngine.ReadProjectedValue(key, vm.StateJson) : vm.State.GetValueOrDefault(key);
            if (actual is null) return "missing_state";
            if (step.NumericEcho && decimal.TryParse(actual, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) && number == step.Args.GetProperty("value").GetDecimal())
                return null;
            return SameValue(actual,step.Value,args.GetProperty("value").ValueKind==JsonValueKind.Number) ? null : "state_mismatch";
        }
        if (args.TryGetProperty("computed", out var computed))
        {
            string key=computed.GetString()!;
            var values=vm.CreateEvaluationContext().Computed;
            string? actual=values.TryGetValue(key, out var direct) ? PreviewStep.Scalar(direct) :
                CustomWidgetScriptEngine.ReadProjectedValue(key,values);
            if (actual is null) return "missing_computed";
            return SameValue(actual,step.Value,args.GetProperty("value").ValueKind==JsonValueKind.Number) ? null : "computed_mismatch";
        }
        return "missing_assertion";
    }

    internal static bool SameListBinding(string? declared, string input)
    {
        if (declared==input) return true;
        static string? Projection(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value=value.Trim();
            if (value.StartsWith("${",StringComparison.Ordinal) && value.EndsWith('}')) value=value[2..^1].Trim();
            if (value.StartsWith('$')) value=value[1..];
            return value.StartsWith("computed.",StringComparison.Ordinal) || value.StartsWith("state.",StringComparison.Ordinal)
                ? value : null;
        }
        return Projection(declared) is { } path && path==Projection(input);
    }

    internal static async Task<string?> ActAsync(CustomWidgetViewModel vm, PreviewStep step, CustomWidgetNodeSpec node)
    {
        if (vm.PreviewRuntime is null || !vm.IsPreviewOnlyInternal || !vm.IsUntrustedStagePreview)
            return "isolated_preview_required";
        var ctx = vm.CreateEvaluationContext();
        string type = node.Type.ToLowerInvariant();
        switch (step.Op)
        {
            case "table_add" or "table_edit":
            {
                if (type!="table") return "wrong_control_type";
                var name = CustomWidgetTableValidation.CollectionName(node);
                if (!CustomWidgetTableValidation.CanWrite(vm.Manifest,name)) return "read_only_collection";
                var column = node.TableColumns.FirstOrDefault(c=>c.Field==step.Args.GetProperty("field").GetString());
                if (column is not {Editable:true} || !WidgetTableData.TryNormalize(column,step.Value,out string cellValue))
                    return "invalid_table_value";
                CustomWidgetRecord? original=null;
                if (step.Op=="table_edit")
                {
                    original=vm.Collections.GetValueOrDefault(name)?.Where(r=>!r.IsDeleted)
                        .ElementAtOrDefault(step.Args.GetProperty("index").GetInt32())?.Clone();
                    if (original is null) return "missing_table_row";
                }
                else if (!node.TableAllowAdd) return "table_add_disabled";
                var record=original?.Clone() ?? new CustomWidgetRecord();
                record.Fields[column.Field]=cellValue;
                if (await vm.CommitTableAsync(name,[record],original) is null) return "table_write_failed";
                break;
            }
            case "adjust":
                if (!WidgetDualInput.Valid(node)) return "wrong_control_type";
                await WidgetDualInput.CommitAsync(vm,node,WidgetDualInput.FromPosition(node,
                    step.Args.GetProperty("x").GetDouble(), step.Args.GetProperty("y").GetDouble()));
                break;
            case "canvas":
            {
                if (type != "canvas") return "wrong_control_type";
                string? gesture = step.Args.GetProperty("event").GetString();
                var actions = gesture switch
                {
                    "down" => node.OnPointerDown,
                    "move" => node.OnPointerMove,
                    "up" => node.OnPointerUp,
                    "item" => node.OnItemClick,
                    _ => node.OnClick
                };
                if (actions.Count == 0) return "no_canvas_handler";
                var (_, _, width, height) = CustomWidgetNativeRenderer.ParseCanvasViewBox(node.ViewBox, node.Width, node.Height);
                if (!double.IsFinite(width) || !double.IsFinite(height)) return "invalid_viewbox";
                double nx = step.Args.TryGetProperty("x", out var rx) ? rx.GetDouble() : .5;
                double ny = step.Args.TryGetProperty("y", out var ry) ? ry.GetDouble() : .5;
                double x = Math.Round(width * nx, 1), y = Math.Round(height * ny, 1);
                if (gesture == "item")
                {
                    // Resolve the current scene after every action. A stale ID must never
                    // simulate an item which no longer exists in the rendered collection.
                    string id = step.Args.GetProperty("shapeId").GetString()!;
                    if (!CustomWidgetNativeRenderer.ResolveCanvasElements(node, ctx).Any(shape =>
                        CustomWidgetExpressionEvaluator.Interpolate(shape.Id, ctx) == id)) return "missing_shape";
                    ctx = ctx.WithPointerEvent(id, x, y);
                }
                else ctx = ctx.WithPointerEvent(node.Id, x, y, Math.Round(nx, 4), Math.Round(ny, 4), gesture is "down" or "move");
                await vm.ExecuteActionsAsync(actions, ctx);
                break;
            }
            case "click":
                if (node.OnClick.Count == 0 && string.IsNullOrWhiteSpace(node.Popover)) return "no_click_handler";
                if (step.Args.TryGetProperty("collection", out var source))
                {
                    string name = source.GetString()!;
                    int index = step.Args.GetProperty("index").GetInt32();
                    // Resolve the displayed ordinal against the current list, preserving the
                    // original source index and stable ID when a filter hides preceding rows.
                    var lists = vm.Manifest.EnumerateAllNodes().Where(n => n.Type is "List" or "ItemsGrid" or "ItemsWrap" &&
                        SameListBinding(n.Items ?? n.Collection, name) &&
                        n.ItemTemplate?.EnumerateAllNodes().Any(child => child.Id == node.Id) == true).Take(2).ToArray();
                    if (lists.Length != 1) return "ambiguous_row";
                    var list = lists[0];
                    name = list.Items ?? list.Collection!;
                    int cap = list.MaxItems > 0 ? list.MaxItems : list.MaxLines > 0 ? list.MaxLines : int.MaxValue;
                    if (index >= cap) return "missing_row";
                    IReadOnlyList<CustomWidgetRecord> records;
                    if (CustomWidgetTableValidation.CanWrite(vm.Manifest, name))
                    {
                        if (!ctx.Collections.TryGetValue(name, out var local)) return "missing_row";
                        records = local;
                    }
                    else
                    {
                        // Only a declared, local projection is replayable. No virtual or
                        // external providers, and no modification of the source through a row.
                        var path = name.StartsWith("${", StringComparison.Ordinal) && name.EndsWith('}')
                            ? name[2..^1].Trim() : name;
                        if (!path.StartsWith("$computed.", StringComparison.Ordinal) &&
                            !path.StartsWith("computed.", StringComparison.Ordinal) &&
                            !path.StartsWith("state.", StringComparison.Ordinal) &&
                            !path.StartsWith("$state.", StringComparison.Ordinal))
                            return "ambiguous_row";
                        records = CustomWidgetScriptEngine.ProjectComputedCollection(path, ctx.Computed, ctx.StateJson);
                    }
                    bool found = false;
                    string? equals = string.IsNullOrWhiteSpace(list.FilterEquals) ? null :
                        CustomWidgetExpressionEvaluator.Interpolate(list.FilterEquals, ctx);
                    for (int i = 0; i < records.Count; i++)
                    {
                        if (records[i].IsDeleted) continue;
                        var item = ctx.WithItem(records[i], i);
                        if (!string.IsNullOrWhiteSpace(list.Filter) && !CustomWidgetExpressionEvaluator.EvaluateCondition(list.Filter, item) ||
                            !string.IsNullOrWhiteSpace(list.ItemTemplate?.When) && !CustomWidgetExpressionEvaluator.EvaluateCondition(list.ItemTemplate.When, item) ||
                            !string.IsNullOrWhiteSpace(list.FilterField) && equals is not null &&
                            !string.Equals(records[i].GetField(list.FilterField), equals, StringComparison.OrdinalIgnoreCase)) continue;
                        if (index-- != 0) continue;
                        if (!string.IsNullOrWhiteSpace(node.When) && !CustomWidgetExpressionEvaluator.EvaluateCondition(node.When, item))
                            return "not_visible";
                        ctx = item;
                        found = true;
                        break;
                    }
                    if (!found) return "missing_row";
                }
                var runtime = vm.PreviewRuntime;
                int sequence = runtime._popoverSequence;
                if (node.OnClick.Count > 0) await vm.ExecuteActionsAsync(node.OnClick, ctx);
                if (runtime.Blocked is null && !string.IsNullOrWhiteSpace(node.Popover))
                {
                    var updated = vm.CreateEvaluationContext();
                    if (ctx.CurrentItem is not null)
                        updated = updated.WithItem(ctx.CurrentItem, ctx.CurrentIndex);
                    string target = CustomWidgetExpressionEvaluator.Interpolate(node.Popover, updated).Trim();
                    if (target.Length > 0 && (sequence == runtime._popoverSequence ||
                        !string.Equals(target, runtime._lastPopover, StringComparison.OrdinalIgnoreCase)))
                        runtime.Navigate(vm.Manifest, "toggle", target);
                }
                break;
            case "submit":
                if (node.OnSubmit.Count == 0) return "no_submit_handler";
                string current = vm.State.GetValueOrDefault(CustomWidgetViewModel.NormalizeStateKey(node.Bind ?? "")) ?? "";
                await vm.ExecuteActionsAsync(node.OnSubmit, ctx.WithEventValue(current));
                break;
            case "toggle" or "input" or "select":
                if (step.Op == "toggle" && type is not ("toggle" or "checkbox") ||
                    step.Op == "input" && type is not ("input" or "textarea" or "autosuggestinput" or "numberbox" or "slider" or "rating" or "timepicker" or "datepicker") ||
                    step.Op == "select" && type is not ("select" or "segmented" or "radiogroup" or "tabs" or "selectorbar"))
                    return "wrong_control_type";
                string binding = (node.Bind ?? "").Trim();
                if (binding.Contains("settings.", StringComparison.OrdinalIgnoreCase) ||
                    binding.StartsWith('$') && !binding.StartsWith("$state.",StringComparison.Ordinal) && !binding.StartsWith("${state.",StringComparison.Ordinal))
                    return "nonlocal_binding";
                if (binding.Length == 0 && node.OnChange.Count == 0) return "unbound";
                string key = CustomWidgetViewModel.NormalizeStateKey(binding);
                string value = step.Args.TryGetProperty("value", out _) ? step.Value :
                    CustomWidgetExpressionEvaluator.IsTruthy(vm.State.GetValueOrDefault(key)) ? "false" : "true";
                if (step.Op=="select" && type=="tabs")
                {
                    int page=WidgetTabKeys.Find(node,value);
                    if(page<0)return "unknown_option";
                    value=WidgetTabKeys.Key(node,page);
                }
                else if (step.Op == "select" && (node.Options.Count > 0
                        ? !node.Options.Any(o => o.Value == value)
                        : !node.Children.Any(c => c.Value == value)))
                    return "unknown_option";
                if (type is "slider" or "numberbox" or "rating" &&
                    (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                     !double.IsFinite(number))) return "invalid_number";
                if (type is "slider" or "numberbox")
                {
                    double max=node.Max>node.Min ? node.Max : type=="slider" ? node.Min+100 : double.MaxValue;
                    double n=double.Parse(value,NumberStyles.Float,CultureInfo.InvariantCulture);
                    if (n<node.Min || n>max) return "outside_control_range";
                    value=WidgetControlNumber.Format(n,node.Step);
                }
                if (type == "timepicker" && value.Length > 0 &&
                    (!TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ||
                     time.Minute % Math.Clamp((int)Math.Round(node.Step >= 1 ? node.Step : 1), 1, 30) != 0))
                    return "invalid_time";
                if (type == "datepicker" && value.Length > 0 &&
                    !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    return "invalid_date";
                if (key.Length > 0) vm.SetStateValueWithoutRebuild(binding, value, notifyLiveBindings: true);
                var changes = node.OnChange.Count == 0 && type == "toggle" ? node.OnClick : node.OnChange;
                if (changes.Count > 0)
                    await vm.ExecuteActionsAsync(changes, vm.CreateEvaluationContext().WithControlValue(node.Type, value));
                break;
            case "drag":
                if (type != "list" || !node.AllowReorder) return "not_reorderable";
                if (!await vm.ReorderCollectionItemsAsync(CustomWidgetTableValidation.CollectionName(node),
                    step.Args.GetProperty("from").GetInt32(), step.Args.GetProperty("to").GetInt32(), node.OnReorder))
                    return "reorder_failed";
                break;
            default: return "unsupported_action";
        }
        return null;
    }

    private const int MaxScriptTicks=60;
    private int _remainder;
    internal int ScriptTicks { get; private set; }
    internal long AdvancedMs { get; private set; }

    // Simulate the visible desktop cadence on an isolated VM. Carry fractional periods across
    // steps and reject excessive work before partially advancing the clock.
    internal void Advance(CustomWidgetViewModel vm,int milliseconds,CancellationToken ct)
    {
        if (milliseconds<=0) return;
        int interval=vm.ResolveEffectiveScriptTickIntervalMs();
        long total=(long)milliseconds+_remainder;
        if (interval>0 && total/interval>MaxScriptTicks-ScriptTicks)
        {
            Blocked="script_tick_budget";
            return;
        }
        void MoveClock(int ms)
        {
            Now=Now.AddMilliseconds(ms);
            AdvancedMs+=ms;
            Fixtures?.Advance(AdvancedMs);
            if (vm.ManifestUsesPomodoro())
                CustomWidgetPomodoroEngine.TryPumpForMode(vm.StateInternal,vm.SettingsInternal,vm.CollectionsInternal,
                    Now,null,out _,vm.ActiveCultureName);
        }
        if(interval<=0)
        {
            _remainder=0;
            MoveClock(milliseconds);
            return;
        }
        int left=milliseconds;
        while(left>=interval-_remainder)
        {
            ct.ThrowIfCancellationRequested();
            int delta=interval-_remainder;
            MoveClock(delta);
            left-=delta;
            _remainder=0;
            vm.TryRunScriptLifecycleHook("onTick",CustomWidgetScriptEngine.DefaultActionTimeoutMs,persistIfMutated:false);
            ScriptTicks++;
            if (Blocked is not null || vm.LastScriptError is not null) return;
        }
        if(left>0)MoveClock(left);
        _remainder=left;
    }
}

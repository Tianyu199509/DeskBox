using System.Text.Json;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Only attached to a disposable preview VM. All effects outside this state are denied.</summary>
internal sealed class WidgetPreviewRuntime
{
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.Now;
    internal string? Blocked { get; private set; }
    internal int ActionCount { get; private set; }
    internal List<string> Actions { get; } = [];
    internal Dictionary<(string Table,string Field),(string Value,System.Globalization.CultureInfo Culture)> VisibleTotals {get;}=new();
    internal HashSet<string> IsolatedVisuals { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> SuppressedEffects { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> SkippedVisuals { get; } = new(StringComparer.Ordinal);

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
            or "pomodoro.toggle" or "pomodoro.reset"))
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
            // The preview dispatcher discards the built-in feedback cue. Only observe its local
            // outcome. Never exempt a chained action, arbitrary audio playback or a live dispatch.
            if (suppressPreviewSideEffects && item.Type == "audio.cue" && item.Then is not { Count: > 0 })
            {
                SuppressedEffects.Add("audio.cue");
                continue;
            }
            if (!Check(item.Type, executing: false)) return;
            CheckDispatched(item.Then, suppressPreviewSideEffects);
        }
    }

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
            if (!vm.State.TryGetValue(state.GetString()!, out var actual)) return "missing_state";
            return step.Value == actual ? null : "state_mismatch";
        }
        if (args.TryGetProperty("computed", out var computed))
        {
            if (!vm.CreateEvaluationContext().Computed.TryGetValue(computed.GetString()!, out JsonElement actual))
                return "missing_computed";
            return step.Value == PreviewStep.Scalar(actual) ? null : "computed_mismatch";
        }
        return "missing_assertion";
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
            case "click":
                if (node.OnClick.Count == 0) return "no_click_handler";
                await vm.ExecuteActionsAsync(node.OnClick, ctx);
                break;
            case "submit":
                if (node.OnSubmit.Count == 0) return "no_submit_handler";
                string current = vm.State.GetValueOrDefault(CustomWidgetViewModel.NormalizeStateKey(node.Bind ?? "")) ?? "";
                await vm.ExecuteActionsAsync(node.OnSubmit, ctx.WithEventValue(current));
                break;
            case "toggle" or "input" or "select":
                if (step.Op == "toggle" && type is not ("toggle" or "checkbox") ||
                    step.Op == "input" && type is not ("input" or "textarea" or "autosuggestinput" or "numberbox" or "slider") ||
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
                if (type is "slider" or "numberbox" && !double.TryParse(value,
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                    return "invalid_number";
                if (key.Length > 0) vm.SetStateValueWithoutRebuild(binding, value, notifyLiveBindings: true);
                if (node.OnChange.Count > 0)
                    await vm.ExecuteActionsAsync(node.OnChange, vm.CreateEvaluationContext().WithEventValue(value));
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

using System.Text.Json;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class CustomWidgetViewModel
{
    private sealed record FormulaCache(WidgetComputedPlan Plan, long State, long Collections, long Script,
        IReadOnlyDictionary<string,JsonElement> Values);
    private FormulaCache? _formulaCache;

    internal void InvalidateFormulaCache() => _formulaCache = null;

    private CustomWidgetEvaluationContext ApplyComputedValues(CustomWidgetEvaluationContext context)
    {
        var plan = _manifest.FormulaPlan;
        if (plan.IsEmpty) return context;
        // Only cache deterministic data bindings. Host/time tokens are sampled on every new context.
        if (!plan.Cacheable) return plan.Apply(context);
        long state = StateMutationVersion, records = CollectionsMutationVersion, script = ComputedMutationVersion;
        if (_formulaCache is { } cache && cache.Plan == plan && cache.State == state &&
            cache.Collections == records && cache.Script == script)
            return context with { Computed = cache.Values };
        var evaluated = plan.Apply(context);
        _formulaCache = new(plan,state,records,script,evaluated.Computed);
        return evaluated;
    }
}

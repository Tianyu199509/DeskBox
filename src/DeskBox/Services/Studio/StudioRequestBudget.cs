using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>One allowance per operation, including transport fallback, retries and work-plan continuations.
/// Explicit caller limits are hard limits. Interactive turns can earn more room from real work.</summary>
public sealed class StudioRequestBudget
{
    internal const int DefaultLimit = 8;
    internal const int ComplexityLimit = 18;
    internal const int Maximum = 36;
    internal StudioTrialProgress Trials { get; } = new();
    private readonly HashSet<string> _milestones = new(StringComparer.Ordinal);
    // Reserve two calls for the next improvement only on a new host-observed milestone.
    internal void Progress(string milestone)
    {
        if (!_adaptive) return;
        lock (_repairAttempts)
        {
            if (Limit >= Maximum || !_milestones.Add(milestone)) return;
            Volatile.Write(ref _limit, Math.Min(Maximum,Limit+2));
        }
    }
    private readonly bool _adaptive;
    private int _limit;
    private int _sent;
    private int _complexity;
    private readonly HashSet<int> _repairAttempts = [];

    internal StudioRequestBudget()
    {
        _adaptive = true;
        _limit = DefaultLimit;
    }

    internal StudioRequestBudget(int limit) => _limit = Math.Max(0, limit);
    internal int Limit => Volatile.Read(ref _limit);
    internal int Remaining => Math.Max(0, Limit - Volatile.Read(ref _sent));

    internal void Observe(JsonObject? manifest, string? script, bool needsRepair, bool multipleSteps = false)
    {
        if (!_adaptive || manifest is null || Limit>=Maximum) return;
        int complexity = multipleSteps ? 1 : 0;
        if (!string.IsNullOrWhiteSpace(script)) complexity++;
        if (manifest["elements"] is JsonObject elements)
        {
            if (elements.Count >= 12) complexity++;
            if (elements.Count >= 32) complexity++;
            if (elements.Any(item => item.Value is JsonObject el &&
                (el["itemTemplate"] is not null || el["onPointerMove"] is not null || el["type"]?.ToString()=="Tabs"))) complexity++;
        }
        if (manifest["popovers"] is JsonObject {Count:>0} || manifest["capsule"] is JsonObject capsule && capsule["primaryAction"] is not null) complexity++;
        if (manifest["collections"] is JsonObject {Count:>0}) complexity++;
        if (manifest["sources"] is JsonArray {Count:>0} || manifest["settings"] is JsonArray {Count:>0}) complexity++;
        lock (_repairAttempts)
        {
            _complexity = Math.Max(_complexity, Math.Min(3,complexity));
            if (needsRepair && _repairAttempts.Count<2)
                _repairAttempts.Add(HashCode.Combine(manifest.ToJsonString(),script));
            int next = Math.Min(Maximum,Math.Min(ComplexityLimit,DefaultLimit+2*_complexity+2*_repairAttempts.Count)+2*_milestones.Count);
            Volatile.Write(ref _limit,next);
        }
    }

    internal bool TrySpend()
    {
        int used;
        do
        {
            used = Volatile.Read(ref _sent);
            if (used >= Limit) return false;
        } while (Interlocked.CompareExchange(ref _sent,used+1,used)!=used);
        return true;
    }
}

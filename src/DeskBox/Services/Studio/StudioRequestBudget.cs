namespace DeskBox.Services;

/// <summary>Provider send allowance shared by every generation and fallback in one Studio operation.</summary>
public sealed class StudioRequestBudget
{
    internal const int DefaultLimit = 8;
    private int _remaining;
    internal StudioRequestBudget(int limit = DefaultLimit) => _remaining = limit;
    internal int Remaining => Volatile.Read(ref _remaining);

    internal bool TrySpend()
    {
        int remaining;
        do
        {
            remaining = Remaining;
            if (remaining <= 0) return false;
        }
        while (Interlocked.CompareExchange(ref _remaining, remaining - 1, remaining) != remaining);
        return true;
    }
}

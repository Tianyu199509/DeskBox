namespace DeskBox.Services.Studio;

/// <summary>One deck per workshop. Rebuilding the page must not shuffle a user's choices.</summary>
internal sealed class StudioInspiration
{
    internal const int BatchSize = 5;
    internal static readonly string[] Topics =
    [
        "Dinner", "Shift", "Skills", "Loans", "Plant",
        "Ideas", "Watch", "Earnings", "Travel", "Choice",
        "Fridge", "Chores", "Gifts", "Wins", "Score",
        "Pet", "Bookshelf", "Packing", "Mood", "Resume"
    ];

    private readonly string[] _deck = [.. Topics];
    private int _offset;

    internal StudioInspiration() => Random.Shared.Shuffle(_deck);
    internal IEnumerable<string> Current => _deck.Skip(_offset).Take(BatchSize);
    internal void Next() => _offset = (_offset + BatchSize) % _deck.Length;
}

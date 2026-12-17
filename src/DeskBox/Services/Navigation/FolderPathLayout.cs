namespace DeskBox.Services;

internal enum FolderPathForm
{
    Title,      // Work › Assets › Photos
    Trail,      // Home › Assets › Photos
    Short,      // Up   Photos   ▾
    Combined    // Photos ▾ (single target, all ancestors in the flyout)
}

/// <summary>Allocate complete controls or fold them. Never use the leaf as leftover space.</summary>
internal readonly record struct FolderPathLayout(
    FolderPathForm Form, double LeafWidth, double ActionWidth, bool ShowMenu)
{
    internal bool Inline => Form == FolderPathForm.Title;
    internal const double Chevron = 12;
    internal const double PointerTarget = 32;
    internal const double TouchTarget = 40;

    internal static FolderPathLayout Calculate(
        IReadOnlyList<double> widths, double titleWidth, double iconWidth, double rowWidth,
        bool touch = false, bool retry = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(widths.Count, 2);
        double action = touch ? TouchTarget : PointerTarget;
        int last = widths.Count - 1;
        double leaf = Math.Max(action, widths[last]);
        double trail = leaf;
        for (int i = 1; i < last; i++)
        {
            trail += Math.Max(action, widths[i]) + Chevron;
        }

        // The host's own More button is always reserved. Never add a second
        // ambiguous ellipsis next to it, or duplicate a visible parent with Up.
        double required = (iconWidth > 0 ? iconWidth + 4 : 0) + Math.Max(action, widths[0]) + Chevron + trail;
        if (!retry && titleWidth >= required)
        {
            return new(FolderPathForm.Title, leaf, action, false);
        }
        if (!retry && last > 1 && rowWidth >= action + Chevron + trail)
        {
            return new(FolderPathForm.Trail, leaf, action, false);
        }

        bool menu = last > 1;
        double remaining = rowWidth - action - (menu ? action : 0);
        if (remaining >= Math.Min(leaf, 56))
        {
            return new(FolderPathForm.Short, Math.Min(remaining, leaf), action, menu);
        }
        return new(FolderPathForm.Combined, Math.Max(0, rowWidth), action, true);
    }
}

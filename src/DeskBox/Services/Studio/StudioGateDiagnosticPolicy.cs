namespace DeskBox.Services;

/// <summary>
/// Severity a diagnostic code carries inside the Studio AI candidate gate (independent of runtime severity).
/// </summary>
internal enum StudioGateSeverity
{
    /// <summary>Advisory only; not reported to the model and not scored.</summary>
    Ignore = 0,

    /// <summary>Reported to the model (aggregated) and counted in the soft tier of the candidate score.</summary>
    Soft = 1,

    /// <summary>Fails the Studio gate; must be repaired before a candidate is considered clean.</summary>
    Blocking = 2
}

/// <summary>
/// Classifies diagnostic codes for the Studio AI gate. Runtime/parser severities stay untouched
/// (e.g. <c>ElementGraphOrphanElement</c> remains <c>IsError: false</c> so existing widgets keep rendering);
/// only the Studio candidate gate promotes selected codes to blocking. Codes are matched as plain strings so
/// diagnostics emitted by other subsystems (layout planner / health analyzer) are honored without a compile-time
/// dependency on them.
/// </summary>
internal static class StudioGateDiagnosticPolicy
{
    public const string GridCellCollision = "layout.grid_cell_collision";
    public const string GridFixedRowsOverflow = "layout.grid_fixed_rows_overflow";
    public const string GridCapacityExceeded = "layout.grid_capacity_exceeded";
    public const string GridOutOfRangeCollapsed = "layout.grid_out_of_range_collapsed";
    public const string RenderOverlap = "layout.render_overlap";
    public const string VerticalOverflow = "layout.vertical_overflow";

    /// <summary>Parser code for an element declared in <c>elements</c> but unreachable from <c>root</c>/popovers.</summary>
    public const string OrphanElement = "ElementGraphOrphanElement";

    /// <summary>Studio-synthesized: element reachable in the pre-turn baseline (or best in-turn candidate) but detached by this edit.</summary>
    public const string EditInducedOrphan = "studio.edit_induced_orphan";

    /// <summary>Studio-synthesized: a state key / source / collection / setting / binding / script export present in the baseline was removed without a removal request.</summary>
    public const string LostFeature = "studio.lost_feature";

    /// <summary>Studio-synthesized: the candidate grew defaultSize/minSize although nobody asked for a size change.</summary>
    public const string UnrequestedSizeGrowth = "studio.unrequested_size_growth";

    private static readonly HashSet<string> BlockingCodes = new(StringComparer.Ordinal)
    {
        GridCellCollision,
        GridFixedRowsOverflow,
        GridCapacityExceeded,
        RenderOverlap,
        EditInducedOrphan,
    };

    private static readonly HashSet<string> CollisionCodes = new(StringComparer.Ordinal)
    {
        GridCellCollision,
        GridFixedRowsOverflow,
        GridCapacityExceeded,
        RenderOverlap,
    };

    /// <summary>
    /// Non-actionable (per compiler) soft diagnostics the Studio gate still reports to the model so the
    /// repair feedback has complete coverage.
    /// </summary>
    private static readonly HashSet<string> AdditionalSoftCodes = new(StringComparer.Ordinal)
    {
        GridOutOfRangeCollapsed,
        OrphanElement,
        LostFeature,
        UnrequestedSizeGrowth,
        "UnboundSetting",
        "UnknownSemanticIconName",
    };

    public static IReadOnlyCollection<string> AllBlockingCodes => BlockingCodes;

    public static StudioGateSeverity Classify(string? code, bool isEditInduced = false)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return StudioGateSeverity.Ignore;
        }

        if (isEditInduced && string.Equals(code, OrphanElement, StringComparison.Ordinal))
        {
            return StudioGateSeverity.Blocking;
        }

        if (BlockingCodes.Contains(code))
        {
            return StudioGateSeverity.Blocking;
        }

        return AdditionalSoftCodes.Contains(code) ? StudioGateSeverity.Soft : StudioGateSeverity.Ignore;
    }

    public static bool IsBlocking(string? code, bool isEditInduced = false) =>
        Classify(code, isEditInduced) == StudioGateSeverity.Blocking;

    /// <summary>True for codes the gate reports as soft even though the compiler does not flag them actionable.</summary>
    public static bool IsAdditionalSoft(string? code) =>
        !string.IsNullOrWhiteSpace(code) && AdditionalSoftCodes.Contains(code);

    /// <summary>Visual collision/overlap codes (scored in the regression tier).</summary>
    public static bool IsCollision(string? code) =>
        !string.IsNullOrWhiteSpace(code) && CollisionCodes.Contains(code);
}

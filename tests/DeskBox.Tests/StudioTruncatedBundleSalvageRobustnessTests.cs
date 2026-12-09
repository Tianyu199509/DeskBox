using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for <see cref="StudioWorkspaceEngine.TrySalvageManifestFromTruncatedWriteBundle(string?, out string)"/>:
/// the salvage routine reports success/failure through its return value, so a truncated
/// model payload that carries a non-string <c>type</c> / popover <c>root</c> must never
/// throw out of it (the orchestrator call site has no try/catch around it).
/// </summary>
public sealed class StudioTruncatedBundleSalvageRobustnessTests
{
    [Fact]
    public void SalvageTruncatedBundle_WithNonStringElementType_DoesNotThrow()
    {
        const string truncated =
            """{"manifest": {"schemaVersion": 1, "id": "custom.salvage", "name": "Salvage", "root": "a", "elements": {"a": {"type": 5, "children": ["b"]}, "b": {"type": "Text", "text": "hel""";

        Exception? ex = Record.Exception(
            () => StudioWorkspaceEngine.TrySalvageManifestFromTruncatedWriteBundle(truncated, out string _));

        Assert.Null(ex);
    }

    [Fact]
    public void SalvageTruncatedBundle_WithNonStringPopoverRoot_DoesNotThrow()
    {
        const string truncated =
            """{"manifest": {"schemaVersion": 1, "id": "custom.salvage", "name": "Salvage", "root": "a", "popovers": {"p": {"root": 7}}, "elements": {"a": {"type": "Stack", "children": ["b"]}, "b": {"type": "Text", "text": "hel""";

        Exception? ex = Record.Exception(
            () => StudioWorkspaceEngine.TrySalvageManifestFromTruncatedWriteBundle(truncated, out string _));

        Assert.Null(ex);
    }

    [Fact]
    public void SalvageTruncatedBundle_WithWellFormedPrefix_StillSalvagesManifest()
    {
        // Control: the robustness change must not alter the happy path.
        const string truncated =
            """{"manifest":{"schemaVersion":1,"id":"custom.salvage-robust","name":"Salvage","root":"main","elements":{"main":{"type":"Stack","children":[]}}},"logicJs":"export function onInit(ctx) {""";

        Exception? ex = Record.Exception(
            () => StudioWorkspaceEngine.TrySalvageManifestFromTruncatedWriteBundle(truncated, out string _));

        Assert.Null(ex);
        Assert.True(
            StudioWorkspaceEngine.TrySalvageManifestFromTruncatedWriteBundle(truncated, out string salvaged));
        Assert.Contains("\"id\"", salvaged, StringComparison.Ordinal);
    }
}

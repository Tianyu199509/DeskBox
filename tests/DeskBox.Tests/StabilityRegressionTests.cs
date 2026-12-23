using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StabilityRegressionTests
{
    [Fact]
    public void DuplicateLaunchAcrossSurfacesIsRejectedUntilTheRequestSettles()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".lnk");
        using var first = FileOpenAdmission.TryAcquire(path);
        Assert.NotNull(first);
        Assert.Null(FileOpenAdmission.TryAcquire(path.ToUpperInvariant()));
        using var other = FileOpenAdmission.TryAcquire(path + ".other");
        Assert.NotNull(other);
        first.Dispose();
        using var next = FileOpenAdmission.TryAcquire(path);
        Assert.NotNull(next);
        first.Dispose();
        Assert.Null(FileOpenAdmission.TryAcquire(path));
    }

    [Fact]
    public void StaleBackdropTargetOrRootCannotUpdateTheReplacement()
    {
        object target = new(), root = new();
        Assert.True(BackdropCallback.IsCurrent(false, target, target, root, root));
        Assert.False(BackdropCallback.IsCurrent(true, target, target, root, root));
        Assert.False(BackdropCallback.IsCurrent(false, target, new(), root, root));
        Assert.False(BackdropCallback.IsCurrent(false, target, target, new(), root));
    }

    [Theory]
    [InlineData("codex-mcp-client", true)]
    [InlineData("openai_codex", true)]
    [InlineData("Codex CLI", true)]
    [InlineData("my-codex-mcp-client", false)]
    public void RecentClientUsesExactNormalizedName(string name, bool expected) =>
        Assert.Equal(expected, McpClientCatalog.Matches(
            McpClientCatalog.Clients.Single(option => option.Id == "codex"), name));

    [Fact]
    public void LostAltReleaseCannotEatTheNextPlainSpace()
    {
        var keys = new WinSpaceHotkeyStateMachine(ReservedHotkeyMode.AltSpace);
        keys.ProcessHook(0xa4, true, false);
        Assert.Equal(ReservedHotkeyEventDisposition.TriggerAndSuppress, keys.ProcessHook(32, true, true));
        keys.ProcessHook(32, false, true);
        Assert.Equal(ReservedHotkeyEventDisposition.PassThrough, keys.ProcessHook(32, true, false));
        Assert.Equal(ReservedHotkeyEventDisposition.PassThrough, keys.ProcessHook(32, false, false));
        keys.ProcessHook(0xa4, true, false);
        Assert.Equal(ReservedHotkeyEventDisposition.TriggerAndSuppress, keys.ProcessHook(32, true, true));
    }
}

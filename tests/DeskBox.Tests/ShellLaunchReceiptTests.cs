using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class ShellLaunchReceiptTests
{
    [Theory]
    [InlineData("")]                     // launched, then worker died
    [InlineData("444241320000")]         // torn acknowledgement
    [InlineData("0000000000000000")]     // foreign / corrupt output
    [InlineData("444241321F000780")]     // ERROR_GEN_FAILURE
    [InlineData("44424132BE060780")]     // RPC_S_CALL_FAILED
    [InlineData("4442413205400080")]     // E_FAIL
    public void LostOrAmbiguousReceiptNeverReplaysTheAction(string hex)
    {
        using var request = new MemoryStream();
        using var response = new MemoryStream(Convert.FromHexString(hex));
        int attempts = 0;
        var result = FileService.DispatchLocal(() =>
        {
            attempts++;
            int hr = IsolatedShellLaunch.Exchange(request, response, 0, 0,
                @"C:\目录\入口.lnk", null, null, null);
            return IsolatedShellLaunch.Classify(IsolatedShellLaunch.Win32Error(hr));
        }, () => throw new InvalidOperationException("A second launch was attempted"), false);

        Assert.Equal(1, attempts);
        Assert.True(request.Length > 9);
        Assert.Equal(ShellLaunchOutcome.Unconfirmed, result);
        Assert.True(result.Handled());
        Assert.True(result.MayHaveLaunched());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1223, true)]  // UAC cancelled
    [InlineData(5, false)]    // access denied
    [InlineData(577, false)]  // image signature rejected
    [InlineData(1260, false)] // policy denied
    public void TerminalResultStopsBothLaunchOrders(int code, bool handled)
    {
        var state = IsolatedShellLaunch.Classify(code);
        Assert.Equal(handled, state.Handled());
        Assert.Equal(code == 0, state.MayHaveLaunched());
        static ShellLaunchOutcome Unexpected() => throw new InvalidOperationException("replay");
        Assert.Equal(state, FileService.DispatchLocal(() => state, Unexpected, false));
        Assert.Equal(state, FileService.DispatchLocal(Unexpected, () => state, true));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(206)]
    [InlineData(267)]
    [InlineData(448)]
    [InlineData(1155)]
    public void ADefiniteRejectionCanUseTheAlternateExactlyOnce(int error)
    {
        var calls = new List<string>();
        var rejected = IsolatedShellLaunch.Classify(error);
        Assert.False(rejected.Handled());
        var result = FileService.DispatchLocal(
            () => { calls.Add("link"); return rejected; },
            () => { calls.Add("target"); return ShellLaunchOutcome.Launched; }, false);
        Assert.Equal(ShellLaunchOutcome.Launched, result);
        Assert.Equal(new[] { "link", "target" }, calls);
        calls.Clear();
        result = FileService.DispatchLocal(
            () => { calls.Add("link"); return rejected; },
            () => { calls.Add("target"); return rejected; }, true);
        Assert.Equal(ShellLaunchOutcome.RetryableFailure, result);
        Assert.Equal(new[] { "target", "link" }, calls);
    }

    [Fact]
    public void ExplorerRpcFailureOnlyPermitsFallbackBeforeActualDispatch()
    {
        var result = new ExplorerShellLaunchNativeCallResult(
            ExplorerShellLaunchNativeCallFailure.NativeFailure, "", 0, 0, 0x3F,
            0, 0, 0, 0, 0, 0, unchecked((int)0x800706BE));
        Assert.Equal(ShellLaunchOutcome.RetryableFailure, IsolatedShellLaunch.ExplorerFailure(result));
        Assert.Equal(ShellLaunchOutcome.Unconfirmed,
            IsolatedShellLaunch.ExplorerFailure(result with { AttemptedPhases = 0x7F }));
        Assert.Equal(ShellLaunchOutcome.UserCancelled, IsolatedShellLaunch.ExplorerFailure(
            result with { AttemptedPhases = 0x7F, ExecuteHResult = unchecked((int)0x800704C7) }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EveryFieldRejectsOversizeOrEmbeddedNulBeforeWriting(int index)
    {
        string[] fields = ["file.lnk", "open", "arg", @"C:\work"];
        foreach (string invalid in new[] { "x\0y", new string('x', 32766) + "\U0001F4C1" })
        {
            fields[index] = invalid;
            AssertRejected(fields[0], fields[1], fields[2], fields[3]);
        }
    }

    [Fact]
    public void EmptyTargetAndCombinedDropOverflowAreTerminalFailures()
    {
        AssertRejected("", null, null, null);
        var arguments = ShortcutFileLauncher.BuildArgumentString(
            Enumerable.Range(0, 2000).Select(i => $@"C:\folder\sample {i}.txt").ToArray());
        Assert.True(arguments.Length > 32767);
        AssertRejected("file.lnk", null, arguments, null);
    }

    private static void AssertRejected(string file, string? verb, string? parameters, string? directory)
    {
        using var request = new MemoryStream();
        using var response = new MemoryStream("DBA2\0\0\0\0"u8.ToArray());
        var result = FileService.DispatchLocal(() =>
        {
            int hr = IsolatedShellLaunch.Exchange(request, response, 0, 0, file, verb, parameters, directory);
            return IsolatedShellLaunch.Classify(IsolatedShellLaunch.Win32Error(hr));
        }, () => throw new InvalidOperationException("Invalid request retried"), false);
        Assert.Equal(0, request.Length);
        Assert.Equal(0, response.Position);
        Assert.Equal(ShellLaunchOutcome.Failed, result);
        Assert.False(result.MayHaveLaunched());
        Assert.False(result.Handled());
    }

    [Fact]
    public void Exactly32767Utf16UnitsRemainEncodable()
    {
        using var request = new MemoryStream();
        using var response = new MemoryStream("DBA2\0\0\0\0"u8.ToArray());
        string field = new string('a', 32765) + "\U0001F4C1";
        Assert.Equal(0, IsolatedShellLaunch.Exchange(request, response, 0, 0, field, field, field, field));
        Assert.Equal(9 + 4 * (4 + 2 * 32767), request.Length);
    }

    [Fact]
    public void CompletedReceiptPreservesSuccessEvenWhenHostExitIsNotAvailable()
    {
        using var request = new MemoryStream();
        using var response = new MemoryStream("DBA2\0\0\0\0"u8.ToArray());
        Assert.Equal(0, IsolatedShellLaunch.Exchange(request, response, 0, 0, "file.lnk", null, null, null));
    }
}

using System.IO.Pipes;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The client's read loop is the only thing that completes a request. It
/// exits on an envelope line past its 32M-char guard, and that exit leaves
/// the pipe itself open and writable. Before the PR-4 review fix a request
/// issued after the loop's FailPending sweep was still written into the
/// pipe and then awaited a response nobody would ever read: for the
/// ceiling-less widget.migrate-* methods that task never completed (the
/// host facades await asynchronously, so the window itself stays usable and
/// the queued host exit still runs).
/// </summary>
public sealed class SettingsIpcClientReaderExitTests
{
    [Fact]
    public async Task ReaderExitOnAPipeThatStaysOpen_FaultsLaterUnboundedRequestsInsteadOfHangingForever()
    {
        string pipeName = "deskbox-tests-ipc-reader-exit-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        Task<SettingsIpcClient> connecting = SettingsIpcClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(2));
        await server.WaitForConnectionAsync();
        SettingsIpcClient client = await connecting;
        await using (client)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += () => disconnected.TrySetResult();

            // One envelope line just past the client's 32M-char guard (ASCII:
            // one byte per char). The server never closes its end, so the pipe
            // stays writable — only the reader is gone.
            byte[] oversized = new byte[33 * 1024 * 1024];
            oversized.AsSpan().Fill((byte)'a');
            oversized[^1] = (byte)'\n';
            _ = PushUntilBrokenAsync(server, oversized);

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(server.IsConnected, "the scenario needs a live pipe with a dead reader");

            // widget.migrate-preview has no client ceiling (infinite).
            Task<(bool Ok, string? Payload, string? Error)> late = client.RequestAsync(
                SettingsIpcMethods.WidgetMigratePreview,
                "{}");

            Assert.True(late.IsCompleted, "a request issued after the reader exited must fail immediately");
            await Assert.ThrowsAsync<IOException>(() => late);
        }
    }

    private static async Task PushUntilBrokenAsync(NamedPipeServerStream server, byte[] payload)
    {
        try
        {
            await server.WriteAsync(payload.AsMemory());
        }
        catch (Exception)
        {
            // The reader stops draining at the guard; disposing the client
            // breaks the still-pending remainder of this write.
        }
    }
}

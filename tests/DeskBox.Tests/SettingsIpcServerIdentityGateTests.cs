using System.Diagnostics;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The pipe identity gate runs on the accept loop, and AcceptLoopAsync calls
/// it outside its try block. The gate's identity provider is a live view over
/// the coordinator's <see cref="Process"/> objects, so it can throw (a
/// process handle disposed under it). Before the PR-4 review fix that one
/// exception faulted the accept loop: the faulted task was fire-and-forget,
/// no later settings host could ever connect again, and every open fell back
/// to the in-process window after a 10s connect timeout. The gate must fail
/// closed on its own failures and leave the accept loop serving.
/// </summary>
public sealed class SettingsIpcServerIdentityGateTests
{
    [Fact]
    public async Task ThrowingIdentityProvider_DropsThatConnection_AndAcceptLoopKeepsServing()
    {
        string pipeName = "deskbox-tests-ipc-identity-gate-" + Guid.NewGuid().ToString("N");
        using Process self = Process.GetCurrentProcess();
        (uint Pid, DateTime? StartTime)? selfIdentity = ((uint)self.Id, self.StartTime);
        int providerCalls = 0;
        int dispatched = 0;

        (uint Pid, DateTime? StartTime)? Probe()
        {
            if (Interlocked.Increment(ref providerCalls) == 1)
            {
                throw new InvalidOperationException("identity probe raced a disposed Process");
            }

            return selfIdentity;
        }

        await using SettingsIpcServer server = SettingsIpcServer.Start(
            pipeName,
            (_, _, _) =>
            {
                Interlocked.Increment(ref dispatched);
                return Task.FromResult<(bool Ok, string? Payload, string? Error)>((true, "pong", null));
            },
            expectedClientIdentityProvider: Probe);

        // 1. A throwing provider must drop the connection (nothing dispatched)
        //    rather than take the accept loop down with it.
        SettingsIpcClient first = await SettingsIpcClient.ConnectAsync(
            pipeName,
            TimeSpan.FromMilliseconds(200),
            attempts: 10);
        await using (first)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => first.RequestAsync(SettingsIpcMethods.Ping));
        }

        Assert.Equal(0, Volatile.Read(ref dispatched));

        // 2. The accept loop must still be alive: the next connection is
        //    served normally. With a dead loop this connect times out,
        //    because nobody recreates the pipe instance.
        SettingsIpcClient second = await SettingsIpcClient.ConnectAsync(
            pipeName,
            TimeSpan.FromMilliseconds(500),
            attempts: 10);
        await using (second)
        {
            (bool ok, string? payload, string? error) = await second.RequestAsync(SettingsIpcMethods.Ping);
            Assert.True(ok, error);
            Assert.Equal("pong", payload);
        }

        Assert.Equal(1, Volatile.Read(ref dispatched));
    }
}

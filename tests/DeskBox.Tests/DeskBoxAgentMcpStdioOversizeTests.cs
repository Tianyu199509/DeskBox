using System.Text;
using System.Text.Json;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// MCP stdio 循环对超限请求行的处理：一条超过 16 MB 的请求不能把整个 stdio 进程带崩，
/// 后面的请求要照常处理。
/// </summary>
public sealed class DeskBoxAgentMcpStdioOversizeTests
{
    private const string NonexistentPipe = "deskbox-nonexistent-pipe";

    private static async Task<string[]> RunLoopAndSplitLinesAsync(string rpcInput)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(rpcInput));
        using var output = new MemoryStream();
        int exitCode = await DeskBoxAgentCliEntry.RunMcpStdioLoopAsync(
            inputOverride: input,
            outputOverride: output,
            pipeNameOverride: NonexistentPipe);

        Assert.Equal(0, exitCode);
        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [Fact]
    public async Task OversizedLine_ReportsJsonRpcError_AndKeepsServingLaterRequests()
    {
        // 17 MB 的参数挤在一行里，后面跟着一条正常请求。
        string oversized =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_validate_manifest\"," +
            "\"arguments\":{\"manifestJson\":\"" + new string('a', 17 * 1024 * 1024) + "\"}}}";
        const string valid = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";

        string[] lines = await RunLoopAndSplitLinesAsync(oversized + "\n" + valid + "\n");

        Assert.Equal(2, lines.Length);
        using (JsonDocument errorDoc = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal(-32600, errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        using (JsonDocument listDoc = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal(2, listDoc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(DeskBoxAgentCliEntry.GetMcpToolSummaries().Count,
                listDoc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
        }
    }

    [Fact]
    public async Task OversizedLineWithoutTrailingNewline_ReportsErrorOnce_AndExitsCleanly()
    {
        string[] lines = await RunLoopAndSplitLinesAsync(new string(' ', 16 * 1024 * 1024 + 64) + "x");

        Assert.Single(lines);
        using JsonDocument errorDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal(-32600, errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task LineUnderLimit_IsStillDelivered()
    {
        // 没超限的长行（约 1 MB）必须原样送达，不能被当成超限丢掉。
        string longButLegal =
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_validate_manifest\"," +
            "\"arguments\":{\"manifestJson\":\"" + new string(' ', 1024 * 1024) + "\"}}}";

        string[] lines = await RunLoopAndSplitLinesAsync(longButLegal + "\n");

        Assert.Single(lines);
        using JsonDocument respDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal(7, respDoc.RootElement.GetProperty("id").GetInt32());
        Assert.True(respDoc.RootElement.TryGetProperty("result", out _));
    }
}

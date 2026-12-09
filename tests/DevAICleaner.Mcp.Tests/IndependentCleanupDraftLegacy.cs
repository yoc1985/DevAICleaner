using System.Text.Json;
using Xunit;

namespace DevAICleaner.Mcp.Tests;

public sealed class IndependentCleanupDraftLegacy
{
    [Fact]
    public async Task SameStdioCatalogAndClosedRoutingWithNoBackendCalls()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var list = (await stdio.ExchangeAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))
            .GetProperty("result").GetProperty("tools");
        Assert.Equal(new[] { "cleaner_cancel_scan", "cleaner_list_candidates", "cleaner_list_roots",
            "cleaner_prepare_cleanup", "cleaner_scan_status", "cleaner_start_scan" },
            list.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal).ToArray());
        using var submission = JsonDocument.Parse("""
            {"action":"recycle","scanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","candidateIds":["bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"]}
            """);
        using var status = JsonDocument.Parse("""{"requestId":"cccccccccccccccccccccccccccccccc"}""");
        var calls = new[] { ("cleaner_request_cleanup", submission.RootElement), ("cleaner_cleanup_request_status", status.RootElement),
            ("cleaner_prepare_cleanup", submission.RootElement) };
        var id = 3;
        foreach (var (name, args) in calls)
        {
            var result = await stdio.CallAsync(id++, name, args);
            StdioTests.AssertToolError(result, "INVALID_ARGUMENT");
        }
        Assert.Empty(fake.Requests);
        Assert.Equal("", stdio.Diagnostics);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;
using ModelContextProtocol.Client;

namespace DevAICleaner.Mcp.Tests;

public sealed class ProcessSmokeTests
{
    [Fact]
    public async Task ProductionAppHostListsExactlySixToolsAndRejectsConfirmationWithoutContactingAnyPipe()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var diagnostics = new ConcurrentQueue<string>();
        await using (var client = await ConnectAsync("DevAICleaner.Mcp.exe", diagnostics, timeout.Token))
        {
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.Equal(new[]
            {
                "cleaner_cancel_scan", "cleaner_list_candidates", "cleaner_list_roots",
                "cleaner_prepare_cleanup", "cleaner_scan_status", "cleaner_start_scan"
            }, tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));

            var result = await client.CallToolAsync("cleaner_list_roots", new Dictionary<string, object?>
            {
                ["confirm"] = "D:\\fake-private\\do-not-echo"
            }, cancellationToken: timeout.Token);
            Assert.True(result.IsError);
            Assert.Equal("INVALID_ARGUMENT", result.StructuredContent!.Value.GetProperty("error").GetString());
            Assert.DoesNotContain("fake-private", result.StructuredContent.Value.GetRawText());
        }
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task OfficialClientGetsAppUnavailableFromTheProcessOnAnIsolatedEndpoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var diagnostics = new ConcurrentQueue<string>();
        await using (var client = await ConnectAsync("DevAICleaner.Mcp.Tests.exe", diagnostics, timeout.Token, protocol: null))
        {
            Assert.Equal(6, (await client.ListToolsAsync(cancellationToken: timeout.Token)).Count);
            var result = await client.CallToolAsync("cleaner_list_roots", cancellationToken: timeout.Token);
            Assert.True(result.IsError);
            Assert.Equal("APP_UNAVAILABLE", result.StructuredContent!.Value.GetProperty("error").GetString());
            Assert.False(result.StructuredContent.Value.GetProperty("recyclingAvailable").GetBoolean());
        }
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task RealAppHostWritesOnlyProtocolAndExitsCleanlyAtEof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(AppContext.BaseDirectory, "DevAICleaner.Mcp.exe"),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start owned fixture process.");
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            var input = process.StandardInput;
            await input.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            await input.FlushAsync(timeout.Token);
            var line = Assert.IsType<string>(await process.StandardOutput.ReadLineAsync(timeout.Token));
            using var json = JsonDocument.Parse(line);
            Assert.Equal(1, json.RootElement.GetProperty("id").GetInt32());
            Assert.True(json.RootElement.TryGetProperty("result", out _));
            // Partial JSON cannot become a request on EOF.
            await input.WriteAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
            input.Close();
            Assert.Equal("", await process.StandardOutput.ReadToEndAsync(timeout.Token));
            Assert.Equal("", await stderr);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
    }

    private static Task<McpClient> ConnectAsync(string appHost, ConcurrentQueue<string> errors, CancellationToken token,
        string? protocol = "2025-11-25") =>
        McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = Path.Combine(AppContext.BaseDirectory, appHost),
            InheritEnvironmentVariables = false,
            ShutdownTimeout = TimeSpan.FromSeconds(2),
            StandardErrorLines = errors.Enqueue
        }), new() { ProtocolVersion = protocol }, cancellationToken: token);
}

// Separate test apphost, compiled only into the tests assembly. Runs the exact production stdio
// composition with a never-listened-on, process-generated endpoint. No production flags or env vars.
internal static class AbsenceSmokeHost
{
    public static Task<int> Main() => McpProcess.RunAsync(new NamedPipeGateway(
        $"DevAICleaner.U5.Tests.Absent.{Guid.NewGuid():N}", Limits.PairingTime, Limits.ChallengeTime));
}

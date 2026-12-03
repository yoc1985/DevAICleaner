using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;
using ModelContextProtocol.Client;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task OfficialSdkUsesExactU5CompositionAndOwnedNativePipeForInspectionOnly() => OnSta(async dispatcher =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var key = Guid.NewGuid();
        var name = Program.Name(key);
        var basePath = Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")
            ?? Environment.GetEnvironmentVariable("TMPDIR")
            ?? throw new InvalidOperationException("Set TMPDIR to the approved fixture work root.");
        var scratch = Path.Combine(basePath, $"u6-e2e-{key:N}");
        var folder = Path.Combine(scratch, "LocalTemp");
        var fixture = Path.Combine(folder, "synthetic-private-old.tmp");
        var data = "Synthetic fixture; must be preserved.";
        Directory.CreateDirectory(scratch);
        try
        {
            Directory.CreateDirectory(folder);
            await using (var stream = new FileStream(fixture, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(data.AsMemory(), token);
            File.SetLastWriteTimeUtc(fixture, DateTime.UtcNow.AddHours(-25));
            var scan = new WindowsScanner(new ScanProtectionContext(folder, []));
            using var access = new AgentAccessService(dispatcher, new AgentScopeScanner(scan), () => ScanSettings.Default,
                () => WindowsAgentEndpoint.Create(name), TimeProvider.System);
            Assert.True(await access.EnableAsync([new(folder, "Área de revisión", [CleanMode.General])]),
                $"Owned native endpoint did not open: {access.LastEvent}.");

            var diagnostics = new ConcurrentQueue<string>();
            await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Command = Path.Combine(AppContext.BaseDirectory, "DevAICleaner.AgentAccess.Tests.exe"),
                Arguments = [key.ToString("N")],
                WorkingDirectory = scratch,
                InheritEnvironmentVariables = false,
                ShutdownTimeout = TimeSpan.FromSeconds(2),
                StandardErrorLines = diagnostics.Enqueue
            }), new() { ProtocolVersion = "2025-11-25" }, cancellationToken: token))
            {
                var tools = await client.ListToolsAsync(cancellationToken: token);
                Assert.Equal(new[]
                {
                    "cleaner_cancel_scan", "cleaner_list_candidates", "cleaner_list_roots",
                    "cleaner_prepare_cleanup", "cleaner_scan_status", "cleaner_start_scan"
                }, tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
                var premature = await client.CallToolAsync("cleaner_prepare_cleanup",
                    new Dictionary<string, object?> { ["confirm"] = true }, cancellationToken: token);
                Assert.True(premature.IsError);
                Assert.Equal("INVALID_ARGUMENT", premature.StructuredContent!.Value.GetProperty("error").GetString());
                Assert.Null(access.Prompt);
                Assert.Equal(AccessPhase.Waiting, access.Phase);

                var listing = client.CallToolAsync("cleaner_list_roots", cancellationToken: token);
                await WaitOnOwnerAsync(access, () => access.Prompt is not null || !access.IsEnabled, token);
                var peer = Assert.IsType<AgentPrompt>(access.Prompt);
                Assert.True(peer.Peer.Pid > 0);
                Assert.NotEqual((uint)Environment.ProcessId, peer.Peer.Pid);
                Assert.Equal("DevAICleaner.AgentAccess.Tests.exe", Path.GetFileName(peer.Peer.Executable), ignoreCase: true);
                Assert.False(listing.IsCompleted);
                // This is the test-owned apphost and synthetic fixture, not a real grant or an automated UI gesture.
                Assert.True(access.Decide(peer, true));

                var roots = Data(await listing).GetProperty("roots");
                var scope = Assert.Single(roots.EnumerateArray());
                Assert.Equal("Área de revisión", scope.GetProperty("label").GetString());
                var rootId = scope.GetProperty("id").GetString();
                var start = Data(await client.CallToolAsync("cleaner_start_scan",
                    new Dictionary<string, object?> { ["rootIds"] = new[] { rootId }, ["mode"] = "general" },
                    cancellationToken: token));
                var scanId = start.GetProperty("scanId").GetString();
                await WaitOnOwnerAsync(access, () => access.LastEvent == AccessEvent.ScanComplete ||
                    access.LastEvent is AccessEvent.ScanPartial or AccessEvent.ScanFailed || !access.IsEnabled, token);
                Assert.Equal(AccessEvent.ScanComplete, access.LastEvent);
                var items = Data(await client.CallToolAsync("cleaner_list_candidates",
                    new Dictionary<string, object?> { ["scanId"] = scanId }, cancellationToken: token));
                var item = Assert.Single(items.GetProperty("candidates").EnumerateArray());
                Assert.False(item.GetProperty("recyclingAvailable").GetBoolean());
                var proposal = Data(await client.CallToolAsync("cleaner_prepare_cleanup",
                    new Dictionary<string, object?> { ["scanId"] = scanId,
                        ["candidateIds"] = new[] { item.GetProperty("id").GetString() } }, cancellationToken: token));
                var id = new OpaqueId(proposal.GetProperty("proposalId").GetString()!);
                Assert.True(await access.OpenReviewAsync(id));
                Assert.Equal(fixture, Assert.Single(access.Review!.Items).PrivatePath, ignoreCase: true);
                Assert.True(access.Discard(id));
                Assert.Equal(data, await File.ReadAllTextAsync(fixture, token));
            }
            await WaitOnOwnerAsync(access, () => !access.IsEnabled && access.LastEvent == AccessEvent.Disconnected,
                token);
            Assert.Empty(diagnostics);
            Assert.Equal(AccessEvent.Disconnected, access.LastEvent);
        }
        finally
        {
            File.Delete(fixture);
            if (Directory.Exists(folder))
                Directory.Delete(folder);
            Directory.Delete(scratch);
        }

        JsonElement Data(ModelContextProtocol.Protocol.CallToolResult result)
        {
            Assert.False(result.IsError, result.StructuredContent?.ToString());
            var payload = result.StructuredContent!.Value;
            Assert.False(payload.GetProperty("recyclingAvailable").GetBoolean());
            Assert.DoesNotContain("synthetic-private-old", payload.GetRawText());
            Assert.DoesNotContain("LocalTemp", payload.GetRawText());
            return payload.GetProperty("data");
        }
    });

    [Fact]
    public void OwnedNativeEndpointDoesNotTakeOverAnExistingInstance()
    {
        var name = Program.Name(Guid.NewGuid());
        using var first = WindowsAgentEndpoint.Create(name);
        using var identity = WindowsIdentity.GetCurrent();
        var acl = Assert.IsType<NamedPipeServerStream>(first.Channel).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(identity.User, acl.GetOwner(typeof(SecurityIdentifier)));
        var access = Assert.IsType<PipeAccessRule>(Assert.Single(
            acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<AuthorizationRule>()));
        Assert.Equal(identity.User, access.IdentityReference);
        Assert.Equal(AccessControlType.Allow, access.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, access.PipeAccessRights);
        Assert.Throws<Win32Exception>(() => WindowsAgentEndpoint.Create(name));
    }
}

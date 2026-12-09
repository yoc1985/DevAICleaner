using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Mcp.ReviewV2;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DevAICleaner.Mcp.Tests;

public sealed class ClientSelectionReviewTests
{
    private const string FirstPath = @"X:\fixture\app\bin", LastPath = @"X:\fixture\test tools\obj",
        UncheckedPath = @"X:\fixture\untouched\obj";
    private static readonly OpaqueId Session = new(new string('a', 32)), Scan = new(new string('b', 32)),
        First = new(new string('c', 32)), Unchecked = new(new string('d', 32)), Last = new(new string('e', 32)),
        Other = new(new string('f', 32));
    private const string Accept = """{"action":"accept","content":{"reviewed":true}}""";
    private const string Decline = """{"action":"decline"}""";

    [Theory]
    [InlineData(false, "Mover a la Papelera")]
    [InlineData(true, "Eliminar permanentemente")]
    public async Task Presents_exact_host_marked_set_and_reports_only_client_input(bool permanent, string action)
    {
        var snapshot = Snapshot(permanent);
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20, snapshot.Marked with { CandidateIds = [Last, First] });
        var callback = await fixture.ReadAsync();
        var form = AssertForm(callback);
        Assert.Equal($"Solo revisión; no autoriza ni ejecuta la acción.\nAcción solicitada: {action}\nRutas marcadas:\n{FirstPath}\n{LastPath}",
            form.GetProperty("message").GetString());
        Assert.DoesNotContain("untouched", form.GetRawText());
        Assert.Equal(new[] { "reviewed" }, form.GetProperty("requestedSchema").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));
        var checkbox = Assert.Single(form.GetProperty("requestedSchema").GetProperty("properties").EnumerateObject());
        Assert.Equal("reviewed", checkbox.Name);
        Assert.Equal("boolean", checkbox.Value.GetProperty("type").GetString());
        Assert.False(checkbox.Value.TryGetProperty("default", out _));

        // A second call cannot acquire the form slot or finish the first call.
        await fixture.CallAsync(21);
        AssertOutcome(await fixture.ReadAsync(), 21, "Busy");
        await fixture.ReplyAsync(callback, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "ReportedAffirmative", affirmative: true);

        // The parent and callback have both completed. A subsequent call takes a separate slot.
        await fixture.CallAsync(22);
        var next = await fixture.ReadAsync();
        AssertForm(next);
        Assert.NotEqual(callback.GetProperty("id").GetRawText(), next.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(next, Decline);
        AssertOutcome(await fixture.ReadAsync(), 22, "Declined");
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"elicitation":{"url":{}}}""")]
    [InlineData("""{"elicitation":{}}""")]
    [InlineData("""{"elicitation":{"form":true}}""")]
    public async Task Requires_explicit_form_capability(string capabilities)
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync(capabilities);
        await fixture.CallAsync(20);
        // A callback in place of the parent result fails this assertion.
        AssertOutcome(await fixture.ReadAsync(), 20, "Unavailable");
    }

    [Fact]
    public async Task Form_capability_does_not_change_the_V1_catalog_or_proposal()
    {
        var app = new TestGateway();
        await using var v1 = new StdioFixture(app);
        var init = await v1.ExchangeAsync("""
            {"jsonrpc":"2.0","id":10,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{"form":{}}},"clientInfo":{"name":"Fixture","version":"1"}}}
            """);
        Assert.Equal("1", init.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());
        await v1.NotifyInitializedAsync();
        var list = await v1.ExchangeAsync("""{"jsonrpc":"2.0","id":11,"method":"tools/list"}""");
        Assert.Equal(new[]
        {
            "cleaner_cancel_scan", "cleaner_list_candidates", "cleaner_list_roots",
            "cleaner_prepare_cleanup", "cleaner_scan_status", "cleaner_start_scan"
        }, list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal));

        var proposal = await v1.CallAsync(12, "cleaner_prepare_cleanup",
            new { scanId = TestGateway.ScanId, candidateIds = new[] { TestGateway.CandidateId } });
        Assert.False(proposal.GetProperty("isError").GetBoolean());
        var content = proposal.GetProperty("structuredContent");
        Assert.Equal(1, content.GetProperty("version").GetInt32());
        Assert.False(content.GetProperty("recyclingAvailable").GetBoolean());
        Assert.Equal(TestGateway.ProposalId, content.GetProperty("data").GetProperty("proposalId").GetString());
        Assert.IsType<PrepareCleanupArgs>(Assert.Single(app.Requests));
    }

    [Theory]
    [InlineData("""{"action":"decline","content":{"reviewed":true}}""", "Declined")]
    [InlineData("""{"action":"cancel","content":{"reviewed":true}}""", "Cancelled")]
    [InlineData("""{"action":"accept","content":{"reviewed":false}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{"reviewed":"true"}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{"reviewed":true,"extra":true}}""", "InvalidReply")]
    public async Task Only_explicit_affirmative_checkbox_on_accept_is_reported(string reply, string status)
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);
        await fixture.ReplyAsync(callback, reply);
        AssertOutcome(await fixture.ReadAsync(), 20, status);
    }

    [Fact]
    public async Task Callback_error_is_nonaffirmative_and_its_text_is_not_echoed()
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);
        await fixture.ErrorAsync(callback);
        var result = await fixture.ReadAsync();
        AssertOutcome(result, 20, "Unavailable");
        Assert.DoesNotContain("synthetic-client-detail", result.GetRawText());
    }

    [Theory]
    [InlineData("session")]
    [InlineData("action")]
    [InlineData("scan")]
    [InlineData("unchecked")]
    [InlineData("subset")]
    [InlineData("repeated")]
    [InlineData("missing-mapping")]
    [InlineData("duplicate-mapping")]
    [InlineData("unsafe-display")]
    [InlineData("path-too-long")]
    [InlineData("message-too-large")]
    public async Task Rejects_mismatched_or_unrepresentable_context_without_a_form(string difference)
    {
        var snapshot = Snapshot();
        var request = snapshot.Marked;
        switch (difference)
        {
            case "action": request = request with { Action = CleanupAction.PermanentDelete }; break;
            case "scan": request = request with { ScanId = Other }; break;
            case "unchecked": request = request with { CandidateIds = [First, Unchecked] }; break;
            case "subset": request = request with { CandidateIds = [First] }; break;
            case "repeated": snapshot = snapshot with { Marked = request with { CandidateIds = [First, First] } }; break;
            case "missing-mapping": snapshot = snapshot with { ReviewedPaths = [new(First, FirstPath)] }; break;
            case "duplicate-mapping":
                snapshot = snapshot with { ReviewedPaths = [.. snapshot.ReviewedPaths, new(First, LastPath)] };
                break;
            case "unsafe-display": snapshot = snapshot with { ReviewedPaths = [new(First, $"{FirstPath}\n{UncheckedPath}"), new(Last, LastPath)] }; break;
            case "path-too-long": snapshot = snapshot with { ReviewedPaths = [new(First, new string('x', 2048)), new(Last, LastPath)] }; break;
            case "message-too-large":
                var rows = Enumerable.Range(1, Limits.ProposalIds)
                    .Select(n => new ClientReviewPath(new(n.ToString("x32")), $@"X:\fixture\{n}\{new string('界', 96)}"))
                    .ToImmutableArray();
                request = request with { CandidateIds = [.. rows.Select(row => row.Id)] };
                snapshot = snapshot with { Marked = request, ReviewedPaths = rows };
                break;
        }
        await using var fixture = new Fixture(snapshot, difference == "session" ? Other : Session);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20, request);
        AssertOutcome(await fixture.ReadAsync(), 20, "ContextMismatch");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Canceled_or_expired_review_cannot_accept_a_late_reply(bool cancel)
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var expired = await fixture.ReadAsync();
        AssertForm(expired);
        if (cancel)
            await fixture.CancelHostContextAsync();
        var cancellation = await fixture.ReadAsync();
        Assert.Equal("notifications/cancelled", cancellation.GetProperty("method").GetString());
        Assert.Equal(expired.GetProperty("id").GetRawText(),
            cancellation.GetProperty("params").GetProperty("requestId").GetRawText());
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");

        await fixture.CallAsync(21);
        var current = await fixture.ReadAsync();
        AssertForm(current);
        Assert.NotEqual(expired.GetProperty("id").GetRawText(), current.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(expired, Accept);
        await fixture.ReplyAsync(current, Decline);
        AssertOutcome(await fixture.ReadAsync(), 21, "Declined");
    }

    private static ClientReviewSnapshot Snapshot(bool permanent = false) => new(Session,
        new(permanent ? CleanupAction.PermanentDelete : CleanupAction.Recycle, Scan, [First, Last]),
        [new(First, FirstPath), new(Unchecked, UncheckedPath), new(Last, LastPath)]);

    private static JsonElement AssertForm(JsonElement frame)
    {
        Assert.Equal("2.0", frame.GetProperty("jsonrpc").GetString());
        Assert.False(frame.TryGetProperty("result", out _));
        Assert.Equal("elicitation/create", frame.GetProperty("method").GetString());
        var form = frame.GetProperty("params");
        Assert.Equal("form", form.GetProperty("mode").GetString());
        Assert.False(form.TryGetProperty("url", out _));
        return form;
    }

    private static void AssertOutcome(JsonElement frame, int id, string status, bool affirmative = false)
    {
        Assert.Equal("2.0", frame.GetProperty("jsonrpc").GetString());
        Assert.Equal(id, frame.GetProperty("id").GetInt32());
        Assert.False(frame.TryGetProperty("method", out _));
        var result = frame.GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(new[] { "affirmative", "source", "status" }, result.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("client-reported-review-input", result.GetProperty("source").GetString());
        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.Equal(affirmative, result.GetProperty("affirmative").GetBoolean());
    }

    // Test-only local framed mailbox: no process, listener, external client or V1 transport changes.
    // The SDK handles JSON-RPC dispatch, callback correlation and parent request completion.
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        private readonly CancellationTokenSource firstContext = new();
        private readonly ClientReviewSnapshot snapshot;
        private readonly LocalWire wire;
        private readonly McpServer server;
        private readonly Task run;
        private readonly ClientSelectionReview review = new();

        internal Fixture(ClientReviewSnapshot snapshot, OpaqueId? session = null)
        {
            this.snapshot = snapshot;
            wire = new(deadline.Token);
            server = McpServer.Create(wire, new McpServerOptions
            {
                ProtocolVersion = McpGateway.ProtocolVersion,
                ScopeRequests = false,
                ServerInfo = new() { Name = "Synthetic review fixture", Version = "2" },
                Handlers = new()
                {
                    CallToolHandler = async (call, token) =>
                    {
                        Assert.Equal("fixture_review", call.Params!.Name);
                        var payload = JsonSerializer.SerializeToElement(call.Params.Arguments);
                        var request = Assert.IsType<CleanupSubmission>(
                            CleanupRequestContract.ReadArguments("cleaner_request_cleanup", payload));
                        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token,
                            call.JsonRpcRequest.Id == new RequestId(20L) ? firstContext.Token : CancellationToken.None);
                        var result = await review.ReviewAsync(call.Server, snapshot, session ?? Session, request, lifetime.Token);
                        return new CallToolResult
                        {
                            StructuredContent = StrictJson.Element(new
                            {
                                source = ClientReportedReviewInput.Source,
                                status = result.Status.ToString(),
                                affirmative = result.IsAffirmative
                            })
                        };
                    }
                }
            });
            run = server.RunAsync(deadline.Token);
        }

        internal async Task InitializeAsync(string capabilities = """{"elicitation":{"form":{}}}""")
        {
            using var offered = StrictJson.Parse(Encoding.UTF8.GetBytes(capabilities));
            await WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 10, method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = ClientSelectionReview.ProjectCapabilities(offered.RootElement),
                    clientInfo = new { name = "Fixture", version = "1" }
                }
            }));
            var init = await ReadAsync();
            Assert.Equal(10, init.GetProperty("id").GetInt32());
            Assert.Equal("2025-11-25", init.GetProperty("result").GetProperty("protocolVersion").GetString());
            await WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        internal Task CallAsync(int id, CleanupSubmission? request = null)
        {
            request ??= snapshot.Marked;
            return WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id, method = "tools/call",
                @params = new
                {
                    name = "fixture_review",
                    arguments = new
                    {
                        action = request.Action == CleanupAction.Recycle ? "recycle" : "permanentDelete",
                        scanId = request.ScanId.Value,
                        candidateIds = request.CandidateIds.Select(id => id.Value)
                    }
                }
            }));
        }

        internal Task ReplyAsync(JsonElement callback, string reply) => WriteAsync($$"""
            {"jsonrpc":"2.0","id":{{callback.GetProperty("id").GetRawText()}},"result":{{reply}}}
            """);

        internal Task ErrorAsync(JsonElement callback) => WriteAsync($$$"""
            {"jsonrpc":"2.0","id":{{{callback.GetProperty("id").GetRawText()}}},"error":{"code":-32603,"message":"synthetic-client-detail"}}
            """);

        internal Task CancelHostContextAsync() => firstContext.CancelAsync();

        internal Task<JsonElement> ReadAsync() => wire.ReadAsync();
        private Task WriteAsync(string json) => wire.WriteAsync(json);

        public async ValueTask DisposeAsync()
        {
            await deadline.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally
            {
                await server.DisposeAsync();
                deadline.Dispose();
                firstContext.Dispose();
            }
        }
    }

    private sealed class LocalWire(CancellationToken lifetime) : ITransport
    {
        private readonly Channel<JsonRpcMessage> inbound = Channel.CreateBounded<JsonRpcMessage>(1);
        private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(1);
        private readonly RollingAdmission admission = new(TimeProvider.System);

        internal async Task<JsonElement> ReadAsync()
        {
            using var frame = StrictJson.Parse(await outbound.Reader.ReadAsync(lifetime));
            return frame.RootElement.Clone();
        }

        internal async Task WriteAsync(string json)
        {
            Assert.True(admission.TryAdmit());
            using var frame = StrictJson.Parse(Encoding.UTF8.GetBytes(json));
            var message = frame.RootElement.Deserialize<JsonRpcMessage>(McpJsonUtilities.ProtocolOptions);
            await inbound.Writer.WriteAsync(Assert.IsAssignableFrom<JsonRpcMessage>(message), lifetime);
        }

        public string? SessionId => null;
        public ChannelReader<JsonRpcMessage> MessageReader => inbound.Reader;

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken token)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.ProtocolOptions);
            Assert.InRange(bytes.Length, 1, Limits.FrameBytes);
            using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            writeDeadline.CancelAfter(Limits.ExchangeTime);
            await outbound.Writer.WriteAsync(bytes, writeDeadline.Token);
        }

        public ValueTask DisposeAsync()
        {
            inbound.Writer.TryComplete();
            outbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

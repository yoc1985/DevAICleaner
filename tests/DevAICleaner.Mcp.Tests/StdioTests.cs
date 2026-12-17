using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;
using JsonRpcRequest = ModelContextProtocol.Protocol.JsonRpcRequest;
using JsonRpcResponse = ModelContextProtocol.Protocol.JsonRpcResponse;

namespace DevAICleaner.Mcp.Tests;

public sealed class StdioTests
{
    [Theory]
    [InlineData("cleaner_list_roots", """{"confirm":false}""")]
    [InlineData("cleaner_start_scan", """{"rootIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"mode":1}""")]
    [InlineData("cleaner_scan_status", """{"ScanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("cleaner_list_candidates", """{"scanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","cursor":null}""")]
    [InlineData("cleaner_cancel_scan", """{"scanId":[]}""")]
    [InlineData("cleaner_prepare_cleanup", """{"scanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","candidateIds":[]}""")]
    [InlineData("cleaner_not_registered", """{}""")]
    public async Task InvalidToolIsRefusedWithoutEnteringTheSdkReader(string name, string arguments)
    {
        await using var probe = new SdkAdmissionProbe();
        await probe.InitializeAsync();
        await probe.AssertToolRefusalAsync(name, arguments, "INVALID_ARGUMENT");
    }

    [Fact]
    public async Task ProposalIdLimitIsRefusedWithoutEnteringTheSdkReader()
    {
        await using var probe = new SdkAdmissionProbe();
        await probe.InitializeAsync();
        var args = JsonSerializer.Serialize(new
        {
            scanId = TestGateway.ScanId,
            candidateIds = Enumerable.Range(1, Limits.ProposalIds + 1).Select(i => i.ToString("x32"))
        });
        await probe.AssertToolRefusalAsync("cleaner_prepare_cleanup", args, "LIMIT_EXCEEDED");
    }

    [Theory]
    [InlineData("""{"name":"Fixture"}""")]
    [InlineData("""{"name":"Fixture","version":"1","title":0}""")]
    [InlineData("""{"name":"Fixture","version":"1","description":{}}""")]
    [InlineData("""{"name":"Fixture","version":"1","websiteUrl":false}""")]
    [InlineData("""{"name":"Fixture","version":"1","icons":{}}""")]
    [InlineData("""{"name":"Fixture","version":"1","icons":[{"src":"fixture","sizes":[12]}]}""")]
    [InlineData("""{"name":"Fixture","version":"1","icons":[{"theme":"dark"}]}""")]
    [InlineData("""{"name":"Fixture","version":"1","unknown":"fixture"}""")]
    public async Task InvalidInitializeIdentityIsRefusedWithoutEnteringTheSdkReader(string client)
    {
        await using var probe = new SdkAdmissionProbe();
        await probe.SendAsync(SdkAdmissionProbe.InitializeFrame(client) + "\n" + SdkAdmissionProbe.Barrier);
        var refusal = await probe.ReadAsync();
        Assert.Equal(1, refusal.GetProperty("id").GetInt32());
        Assert.Equal(-32602, refusal.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("ping", (await probe.ReadRequestAsync()).Method);
        Assert.False(probe.HasQueuedMessages);
    }

    [Fact]
    public async Task ValidSdkAdmissionContainsOnlyTheSupportedProjection()
    {
        await using var probe = new SdkAdmissionProbe();
        await probe.InitializeAsync("""
            {"name":"Fixture Client","version":"7","title":"Fixture title","description":"Fixture description",
             "websiteUrl":"https://example.invalid","icons":[{"src":"data:image/png;base64,AA==","mimeType":"image/png",
             "sizes":["48x48"],"theme":"dark"}]}
            """);
        await probe.SendAsync("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"cleaner_list_candidates","_meta":{"ignored":"fixture"},"arguments":{"scanId":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}}}
            """);
        var admitted = await probe.ReadRequestAsync();
        Assert.Equal("tools/call", admitted.Method);
        using var args = JsonDocument.Parse(admitted.Params!.ToJsonString());
        Assert.Equal(new[] { "arguments", "name" }, args.RootElement.EnumerateObject().Select(p => p.Name).Order());
        var scanId = Assert.Single(args.RootElement.GetProperty("arguments").EnumerateObject());
        Assert.Equal("scanId", scanId.Name);
        Assert.Equal(TestGateway.ScanId, scanId.Value.GetString());
        Assert.False(probe.HasQueuedMessages);
    }

    [Fact]
    public async Task SchemasMatchTheSixTypedOperationsAndResultsAreInspectionOnly()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var tools = (await stdio.ExchangeAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))
            .GetProperty("result").GetProperty("tools");
        var shapes = new (string Name, string[] Required, string[] Optional, object Args, string ResultKey)[]
        {
            ("cleaner_list_roots", [], [], new {}, "roots"),
            ("cleaner_start_scan", ["rootIds", "mode"], [], new { rootIds = new[] { TestGateway.RootId }, mode = "general" }, "scanId"),
            ("cleaner_scan_status", ["scanId"], [], new { scanId = TestGateway.ScanId }, "scan"),
            ("cleaner_list_candidates", ["scanId"], ["cursor"], new { scanId = TestGateway.ScanId, cursor = TestGateway.CursorId }, "candidates"),
            ("cleaner_cancel_scan", ["scanId"], [], new { scanId = TestGateway.ScanId }, "cancellationRequested"),
            ("cleaner_prepare_cleanup", ["scanId", "candidateIds"], [], new { scanId = TestGateway.ScanId, candidateIds = new[] { TestGateway.CandidateId } }, "proposalId")
        };
        Assert.Equal(shapes.Select(s => s.Name).Order(), tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order());
        var id = 3;
        foreach (var shape in shapes)
        {
            var schema = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == shape.Name)
                .GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(shape.Required.Order(), schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).Order());
            Assert.Equal(shape.Required.Concat(shape.Optional).Order(),
                schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
            var response = await stdio.CallAsync(id++, shape.Name, shape.Args);
            Assert.False(response.GetProperty("isError").GetBoolean());
            var structured = response.GetProperty("structuredContent");
            Assert.Equal(1, structured.GetProperty("version").GetInt32());
            Assert.False(structured.GetProperty("recyclingAvailable").GetBoolean());
            var data = structured.GetProperty("data");
            Assert.True(data.TryGetProperty(shape.ResultKey, out var value));
            var message = Assert.Single(response.GetProperty("content").EnumerateArray());
            Assert.Equal("text", message.GetProperty("type").GetString());
            if (shape.ResultKey == "candidates")
            {
                var candidate = Assert.Single(value.EnumerateArray());
                Assert.Equal(100L, candidate.GetProperty("estimatedBytes").GetInt64());
                Assert.Equal(JsonValueKind.Null, data.GetProperty("nextCursor").ValueKind);
                Assert.False(candidate.GetProperty("recyclingAvailable").GetBoolean());
                Assert.Equal(new[] { "estimatedBytes", "id", "reason", "recyclingAvailable", "risk", "rule" },
                    candidate.EnumerateObject().Select(p => p.Name).Order());
                Assert.Equal("estimatedBytes indica el tamaño lógico de cada hallazgo en bytes, no el espacio que se puede recuperar. " +
                    "Si nextCursor no es nulo, hay más resultados.", message.GetProperty("text").GetString());
            }
            else
                Assert.Equal("Consulta los datos estructurados.", message.GetProperty("text").GetString());
        }
        Assert.Collection(fake.Requests,
            a => Assert.IsType<ListRootsArgs>(a),
            a => Assert.Equal(ScanMode.General, Assert.IsType<StartScanArgs>(a).Mode),
            a => Assert.Equal(new OpaqueId(TestGateway.ScanId), Assert.IsType<ScanStatusArgs>(a).ScanId),
            a => Assert.Equal(new OpaqueId(TestGateway.CursorId), Assert.IsType<ListCandidatesArgs>(a).Cursor),
            a => Assert.Equal(new OpaqueId(TestGateway.ScanId), Assert.IsType<CancelScanArgs>(a).ScanId),
            a => Assert.Equal(new OpaqueId(TestGateway.CandidateId), Assert.Single(Assert.IsType<PrepareCleanupArgs>(a).CandidateIds)));
    }

    [Theory]
    [InlineData("cleaner_list_roots", """{"confirm":false}""")]
    [InlineData("cleaner_start_scan", """{"rootIds":[],"mode":"development","path":"D:\\fake-private\\data"}""")]
    [InlineData("cleaner_start_scan", """{"rootIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"mode":0}""")]
    [InlineData("cleaner_start_scan", """{"rootIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"mode":"Development"}""")]
    [InlineData("cleaner_start_scan", """{"rootIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"mode":"general"}""")]
    [InlineData("cleaner_scan_status", """{"ScanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("cleaner_list_candidates", """{"scanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","cursor":null}""")]
    [InlineData("cleaner_cancel_scan", """{"scanId":"D:\\fake-private"}""")]
    [InlineData("cleaner_prepare_cleanup", """{"scanId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","candidateIds":[],"confirm":true}""")]
    [InlineData("cleaner_execute", """{"secret":"fake-private"}""")]
    public async Task InvalidToolDoesNotReachBackend(string name, string json)
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        using var args = JsonDocument.Parse(json);
        var response = await stdio.CallAsync(2, name, args.RootElement);
        AssertToolError(response, "INVALID_ARGUMENT");
        Assert.DoesNotContain("fake-private", response.GetRawText());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ProposalIdLimitAppliesBeforeBackend()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var result = await stdio.CallAsync(2, "cleaner_prepare_cleanup", new
        {
            scanId = TestGateway.ScanId,
            candidateIds = Enumerable.Range(1, Limits.ProposalIds + 1).Select(i => i.ToString("x32")).ToArray()
        });
        AssertToolError(result, "LIMIT_EXCEEDED");
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"cleaner_list_roots","arguments":{"confirm":0,"confi\u0072m":1}}}""", -32700)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"ping","params":{"_meta":{"value":"\uD800"}}}""", -32700)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"ping",}""", -32700)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"ping","extra":"fake-private"}""", -32600)]
    [InlineData("""{"jsonrpc":"2.0","id":"D:\\fake-private\\candidate","method":"ping"}""", -32600)]
    [InlineData("""[{"jsonrpc":"2.0","id":2,"method":"ping"}]""", -32600)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"resources/list"}""", -32601)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"cleaner_list_roots","arguments":null}}""", -32602)]
    [InlineData("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"cleaner_list_roots","confirm":"fake-private"}}""", -32602)]
    public async Task MalformedAndUnregisteredEnvelopesAreSafe(string frame, int code)
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var response = await stdio.ExchangeAsync(frame);
        Assert.Equal(code, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain("fake-private", response.GetRawText());
        Assert.Empty(fake.Requests);
        Assert.Equal("", stdio.Diagnostics);
    }

    [Fact]
    public async Task BadUtf8DoesNotReachSdk()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        var raw = """{"jsonrpc":"2.0","id":1,"method":"X"}"""u8.ToArray();
        raw[Array.IndexOf(raw, (byte)'X')] = 0xff;
        await stdio.WriteAsync(raw.Concat(new[] { (byte)'\n' }).ToArray());
        Assert.Equal(-32700, (await stdio.ReadAsync()).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task InitializeAndItsNotificationPrecedeToolRequests()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        const string list = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";
        Assert.Equal(-32001, (await stdio.ExchangeAsync(list)).GetProperty("error").GetProperty("code").GetInt32());
        await stdio.InitializeAsync(notify: false);
        Assert.Equal(-32001, (await stdio.ExchangeAsync(list.Replace("\"id\":2", "\"id\":3"))).GetProperty("error").GetProperty("code").GetInt32());
        await stdio.NotifyInitializedAsync();
        Assert.True((await stdio.ExchangeAsync(list.Replace("\"id\":2", "\"id\":4"))).TryGetProperty("result", out _));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task FrameLimitIsInUtf8BytesNotCharactersAndAnOversizeLineCloses()
    {
        await using var stdio = new StdioFixture(new TestGateway());
        var head = """{"jsonrpc":"2.0","id":1,"method":"ping","params":{"_meta":{"label":""" + "\"";
        const string tail = "\"}}}";
        var budget = Limits.FrameBytes - Encoding.UTF8.GetByteCount(head + tail);
        var padding = new string('é', budget / 2) + (budget % 2 == 0 ? "" : "a");
        var exact = head + padding + tail;
        Assert.Equal(Limits.FrameBytes, Encoding.UTF8.GetByteCount(exact));
        Assert.Equal(1, (await stdio.ExchangeAsync(exact)).GetProperty("id").GetInt32());
        await stdio.WriteAsync(Encoding.UTF8.GetBytes(exact.Insert(head.Length, "a") + "\n"));
        Assert.Null(await stdio.ReadLineAsync());
    }

    [Fact]
    public async Task EofDropsAnIncompleteLineWithoutResponse()
    {
        var fake = new TestGateway();
        await using var stdio = new StdioFixture(fake);
        await stdio.WriteAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"""u8.ToArray());
        stdio.CloseInput();
        Assert.Null(await stdio.ReadLineAsync());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task EveryCompleteFrameConsumesAdmissionBeforeDispatch()
    {
        var fake = new TestGateway();
        var clock = new ManualClock();
        await using var stdio = new StdioFixture(fake, clock);
        await stdio.InitializeAsync(); // request + notification
        Assert.Equal(-32700, (await stdio.ExchangeAsync("{")).GetProperty("error").GetProperty("code").GetInt32());
        for (var i = 0; i < 57; i++)
            Assert.True((await stdio.ExchangeAsync(Ping(i + 2))).TryGetProperty("result", out _));
        var refusal = await stdio.ExchangeAsync(Ping(59));
        Assert.Equal("LIMIT_EXCEEDED", refusal.GetProperty("error").GetProperty("message").GetString());
        Assert.Null(await stdio.ReadLineAsync());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void RollingWindowDoesNotResetOnWallClockMinutesAndExpiresAtExactlySixtySeconds()
    {
        var time = new ManualClock();
        var admission = new RollingAdmission(time);
        Assert.True(admission.TryAdmit());
        time.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 59; i++)
            Assert.True(admission.TryAdmit());
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(admission.TryAdmit());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(admission.TryAdmit());
        Assert.False(admission.TryAdmit());
    }

    [Fact]
    public async Task NoSecondRequestIsQueuedAndOnlyValidCancellationReachesActiveTool()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new TestGateway
        {
            Roots = async token =>
            {
                using var callback = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await cancelled.Task;
                return Outcome<ListRootsResult>.Failure(ErrorCode.APP_UNAVAILABLE);
            }
        };
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        await stdio.SendCallAsync(2, "cleaner_list_roots", new { });
        await entered.Task.WaitAsync(stdio.Token);
        await stdio.SendCallAsync(3, "cleaner_start_scan", new { rootIds = new[] { TestGateway.RootId }, mode = "general" });
        var busy = await stdio.ReadAsync();
        Assert.Equal(3, busy.GetProperty("id").GetInt32());
        Assert.Equal("LIMIT_EXCEEDED", busy.GetProperty("error").GetProperty("message").GetString());

        await stdio.WriteAsync(Encoding.UTF8.GetBytes("""
            {"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2,"reason":1}}
            {"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":3}}
            """ + "\n"));
        var ping = await stdio.ExchangeAsync(Ping(4)); // a wire-order barrier after both notifications
        Assert.Equal(4, ping.GetProperty("id").GetInt32());
        Assert.False(cancelled.Task.IsCompleted);

        await stdio.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}"""u8.ToArray().Concat(new[] { (byte)'\n' }).ToArray());
        AssertToolError((await stdio.ReadAsync()).GetProperty("result"), "APP_UNAVAILABLE");
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Stalled_response_write_cancels_the_transport()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Limits.ExchangeTime);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var lifetime = new CancellationTokenSource();
        var input = new Pipe();
        using var reader = input.Reader.AsStream();
        using var writer = input.Writer.AsStream();
        using var output = new StalledOutput();
        await using var transport = new BoundedStdio(reader, output, TimeProvider.System, lifetime);
        var receive = transport.ReceiveAsync();
        try
        {
            await writer.WriteAsync(Encoding.UTF8.GetBytes(Ping(1) + "\n"), guard.Token);
            var request = Assert.IsType<JsonRpcRequest>(await transport.MessageReader.ReadAsync(guard.Token));
            var sending = transport.SendMessageAsync(new JsonRpcResponse { Id = request.Id, Result = null });
            var writeToken = await output.Entered.Task.WaitAsync(guard.Token);
            // A watchdog timeout is a test failure, not the expected write cancellation.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(9)));
            Assert.True(writeToken.IsCancellationRequested);
            Assert.True(lifetime.IsCancellationRequested);
            await receive.WaitAsync(guard.Token);
        }
        finally
        {
            transport.Stop();
            output.Release();
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task UnauthorizedStaleAndFaultedResultsDoNotEchoValues()
    {
        var fake = new TestGateway
        {
            Roots = _ => throw new IOException(@"D:\fake-private\synthetic-candidate.log")
        };
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var denied = await stdio.CallAsync(2, "cleaner_start_scan", new { rootIds = new[] { TestGateway.ScanId }, mode = "general" });
        AssertToolError(denied, "ACCESS_DENIED");
        var stale = await stdio.CallAsync(3, "cleaner_scan_status", new { scanId = TestGateway.RootId });
        AssertToolError(stale, "STALE_SCAN");
        var faulted = await stdio.CallAsync(4, "cleaner_list_roots", new { });
        AssertToolError(faulted, "APP_UNAVAILABLE");
        Assert.DoesNotContain("fake-private", faulted.GetRawText());
        Assert.Equal("Error en el enlace local de DevAICleaner." + Environment.NewLine, stdio.Diagnostics);
    }

    [Fact]
    public async Task APathInARootLabelCannotReachStdout()
    {
        var fake = new TestGateway
        {
            Roots = _ => Task.FromResult(Outcome<ListRootsResult>.Success(
                new([new(new(TestGateway.RootId), @"D:\fake-private\private-label")])))
        };
        await using var stdio = new StdioFixture(fake);
        await stdio.InitializeAsync();
        var result = await stdio.CallAsync(2, "cleaner_list_roots", new { });
        AssertToolError(result, "APP_UNAVAILABLE");
        Assert.DoesNotContain("fake-private", result.GetRawText());
    }

    internal static void AssertToolError(JsonElement result, string code)
    {
        Assert.True(result.GetProperty("isError").GetBoolean());
        var content = result.GetProperty("structuredContent");
        Assert.False(content.GetProperty("recyclingAvailable").GetBoolean());
        Assert.Equal(code, content.GetProperty("error").GetString());
    }

    private static string Ping(int id) => $$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""";

    private sealed class StalledOutput : MemoryStream
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(cancellationToken);
            return new(released.Task.WaitAsync(cancellationToken));
        }

        internal void Release() => released.TrySetResult();
    }

    // Observe the real SDK-facing reader, with a stub only for the initialize acknowledgement.
    // A following ping occupies the slot iff the earlier frame was refused before dispatch.
    private sealed class SdkAdmissionProbe : IAsyncDisposable
    {
        internal const string Barrier = """{"jsonrpc":"2.0","id":99,"method":"ping"}""";
        private readonly Pipe input = new();
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        private readonly Stream inputStream;
        private readonly Stream outputStream;
        private readonly StreamReader output;
        private readonly BoundedStdio transport;
        private readonly Task pump;

        internal SdkAdmissionProbe()
        {
            var replies = new Pipe();
            inputStream = input.Reader.AsStream();
            outputStream = replies.Writer.AsStream();
            output = new StreamReader(replies.Reader.AsStream(), new UTF8Encoding(false, true));
            transport = new BoundedStdio(inputStream, outputStream, TimeProvider.System, deadline);
            pump = transport.ReceiveAsync();
        }

        internal bool HasQueuedMessages => transport.MessageReader.TryPeek(out _);
        internal static string InitializeFrame(string client) => $$$$"""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"experimental":{"fixture":true}},"clientInfo":{{{{client.ReplaceLineEndings(" ")}}}},"_meta":{"fixture":true}}}
            """;

        internal async Task InitializeAsync(string client = """{"name":"Fixture","version":"1"}""")
        {
            await SendAsync(InitializeFrame(client));
            var init = await ReadRequestAsync();
            Assert.Equal("initialize", init.Method);
            using var projected = JsonDocument.Parse(init.Params!.ToJsonString());
            Assert.Equal(new[] { "capabilities", "clientInfo", "protocolVersion" },
                projected.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Empty(projected.RootElement.GetProperty("capabilities").EnumerateObject());
            var identity = projected.RootElement.GetProperty("clientInfo");
            Assert.Equal(new[] { "name", "version" }, identity.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal("Local MCP Client", identity.GetProperty("name").GetString());
            Assert.Equal("1", identity.GetProperty("version").GetString());
            await transport.SendMessageAsync(new JsonRpcResponse { Id = init.Id, Result = null }, deadline.Token);
            Assert.Equal(1, (await ReadAsync()).GetProperty("id").GetInt32());
            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        internal async Task AssertToolRefusalAsync(string name, string args, string error)
        {
            await SendAsync($$$"""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{{{args}}}}}
                {{{Barrier}}}
                """);
            var refusal = await ReadAsync();
            Assert.Equal(2, refusal.GetProperty("id").GetInt32());
            AssertToolError(refusal.GetProperty("result"), error);
            Assert.Equal("ping", (await ReadRequestAsync()).Method);
            Assert.False(HasQueuedMessages);
        }

        internal async Task<JsonRpcRequest> ReadRequestAsync() =>
            Assert.IsType<JsonRpcRequest>(await transport.MessageReader.ReadAsync(deadline.Token));

        internal async Task SendAsync(string text) => await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), deadline.Token);

        internal async Task<JsonElement> ReadAsync()
        {
            using var json = JsonDocument.Parse(Assert.IsType<string>(await output.ReadLineAsync(deadline.Token)));
            return json.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                input.Writer.Complete();
                await pump.WaitAsync(TimeSpan.FromSeconds(6));
            }
            finally
            {
                await transport.DisposeAsync();
                inputStream.Dispose();
                outputStream.Dispose();
                output.Dispose();
                deadline.Dispose();
            }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        internal void Advance(TimeSpan by) => ticks += by.Ticks;
    }
}

internal sealed class StdioFixture : IAsyncDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
    private readonly Pipe input = new();
    private readonly Pipe output = new();
    private readonly StringWriter diagnostics = new();
    private readonly StreamReader reader;
    private readonly Task host;

    internal StdioFixture(IAppGateway gateway, TimeProvider? time = null)
    {
        reader = new(output.Reader.AsStream(), new UTF8Encoding(false, true));
        host = RunAsync(gateway, time);
    }

    internal CancellationToken Token => timeout.Token;
    internal string Diagnostics => diagnostics.ToString();

    private async Task RunAsync(IAppGateway gateway, TimeProvider? time)
    {
        using var stdin = input.Reader.AsStream();
        using var stdout = output.Writer.AsStream();
        await McpGateway.RunAsync(stdin, stdout, gateway, diagnostics, Token, time);
    }

    internal async Task InitializeAsync(bool notify = true)
    {
        var result = await ExchangeAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"D:\\fake-private","version":"1"}}}
            """);
        Assert.Equal("2025-11-25", result.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.DoesNotContain("fake-private", result.GetRawText());
        if (notify)
            await NotifyInitializedAsync();
    }

    internal Task NotifyInitializedAsync() => WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""" + "\n");
    internal async Task<JsonElement> ExchangeAsync(string json)
    {
        await WriteAsync(json + "\n");
        return await ReadAsync();
    }

    internal async Task<JsonElement> CallAsync(int id, string name, object args)
    {
        await SendCallAsync(id, name, args);
        return (await ReadAsync()).GetProperty("result");
    }

    internal Task SendCallAsync(int id, string name, object args) => WriteAsync(JsonSerializer.Serialize(
        new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments = args } }) + "\n");

    internal async Task<JsonElement> ReadAsync()
    {
        using var json = JsonDocument.Parse(Assert.IsType<string>(await ReadLineAsync()));
        return json.RootElement.Clone();
    }

    internal ValueTask<string?> ReadLineAsync() => reader.ReadLineAsync(Token);
    private Task WriteAsync(string text) => WriteAsync(Encoding.UTF8.GetBytes(text));
    internal async Task WriteAsync(byte[] bytes) => await input.Writer.WriteAsync(bytes, Token);
    internal void CloseInput() => input.Writer.Complete();

    public async ValueTask DisposeAsync()
    {
        CloseInput();
        try { await host.WaitAsync(TimeSpan.FromSeconds(12)); }
        finally
        {
            reader.Dispose();
            timeout.Dispose();
            diagnostics.Dispose();
        }
    }
}

internal sealed class TestGateway : IAppGateway
{
    internal const string RootId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ScanId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        CandidateId = "cccccccccccccccccccccccccccccccc", CursorId = "dddddddddddddddddddddddddddddddd",
        ProposalId = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    internal List<IArguments> Requests { get; } = [];
    internal Func<CancellationToken, Task<Outcome<ListRootsResult>>> Roots { get; init; } =
        _ => Success(new ListRootsResult([new(new(RootId), "Raíz compartida")]));

    public Task<Outcome<ListRootsResult>> ListRootsAsync(ListRootsArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return Roots(token);
    }

    public Task<Outcome<StartScanResult>> StartScanAsync(StartScanArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return args.RootIds.All(id => id.Value == RootId) ? Success(new StartScanResult(new(ScanId)))
            : Task.FromResult(Outcome<StartScanResult>.Failure(ErrorCode.ACCESS_DENIED));
    }

    public Task<Outcome<ScanStatusResult>> ScanStatusAsync(ScanStatusArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return args.ScanId.Value == ScanId ? Success(new ScanStatusResult(new(new(ScanId), ScanState.Partial, 3, 1, 2)))
            : Task.FromResult(Outcome<ScanStatusResult>.Failure(ErrorCode.STALE_SCAN));
    }

    public Task<Outcome<ListCandidatesResult>> ListCandidatesAsync(ListCandidatesArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return Success(new ListCandidatesResult(
            [new(new(CandidateId), 100, CandidateRisk.Low, CandidateRule.DotnetObj, CandidateReason.InspectionOnly, false)], null));
    }

    public Task<Outcome<CancelScanResult>> CancelScanAsync(CancelScanArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return Success(new CancelScanResult(true));
    }

    public Task<Outcome<PrepareCleanupResult>> PrepareCleanupAsync(PrepareCleanupArgs args, CancellationToken token)
    {
        Requests.Add(args);
        return Success(new PrepareCleanupResult(new(ProposalId), 1, 0, DateTimeOffset.UtcNow.AddMinutes(2)));
    }

    private static Task<Outcome<T>> Success<T>(T result) where T : class, IResult => Task.FromResult(Outcome<T>.Success(result));
}

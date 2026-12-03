using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.Mcp.Tests;

public sealed class PipeTests
{
    [Fact]
    public async Task ValidPairingWaitsForReadyAndUsesOneSequentialConnection()
    {
        using var fixture = new PipeFixture();
        await using var client = fixture.Client();
        var call = client.ListRootsAsync(new(), fixture.Token);
        await fixture.AwaitHelloAsync();
        await fixture.SendAndReceiveProofAsync();

        using (var probe = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token))
        {
            probe.CancelAfter(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await fixture.Server.ReadExactlyAsync(new byte[1], probe.Token));
        }
        Assert.False(call.IsCompleted);
        var busy = await client.CancelScanAsync(new(new(TestGateway.ScanId)), fixture.Token);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, busy.Error);

        await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Ready, fixture.Token);
        var roots = await PipeWire.ReadRequestAsync(fixture.Server, 1, fixture.Token);
        Assert.Equal(Operation.ListRoots, roots.Operation);
        await PipeWire.WriteSuccessAsync(fixture.Server, roots,
            new ListRootsResult([new(new(TestGateway.RootId), "Raíz de prueba")]), fixture.Token);
        Assert.Equal("Raíz de prueba", Assert.Single((await call).Value!.Roots).Label);

        var scan = client.ScanStatusAsync(new(new(TestGateway.ScanId)), fixture.Token);
        var request = await PipeWire.ReadRequestAsync(fixture.Server, 2, fixture.Token);
        Assert.Equal(Operation.ScanStatus, request.Operation);
        Assert.Equal(new OpaqueId(TestGateway.ScanId), Assert.IsType<ScanStatusArgs>(request.Arguments).ScanId);
        await PipeWire.WriteErrorAsync(fixture.Server, request, ErrorCode.STALE_SCAN, fixture.Token);
        Assert.Equal(ErrorCode.STALE_SCAN, (await scan).Error);
    }

    [Theory]
    [InlineData("early-operation")]
    [InlineData("bad-nonce")]
    [InlineData("repeated-challenge")]
    [InlineData("not-ready")]
    [InlineData("rejected")]
    [InlineData("expired-challenge")]
    [InlineData("expired-pairing")]
    public async Task InvalidHandshakeClosesWithoutAttemptingOperationOrReconnect(string scenario)
    {
        using var fixture = new PipeFixture();
        await using var client = fixture.Client(scenario == "expired-pairing" ? TimeSpan.FromMilliseconds(300) : null,
            scenario == "expired-challenge" ? TimeSpan.FromMilliseconds(300) : null);
        var call = client.ListRootsAsync(new(), fixture.Token);
        await fixture.AwaitHelloAsync();
        switch (scenario)
        {
            case "early-operation":
                await PipeWire.WriteRequestAsync(fixture.Server, 1, new ListRootsArgs(), fixture.Token);
                break;
            case "bad-nonce":
                await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Accepted, fixture.Token);
                await fixture.Server.WriteAsync(Frame("""{"version":1,"kind":"challenge","body":{"nonce":"fake-private-nonce"}}"""),
                    fixture.Token);
                break;
            case "repeated-challenge":
                var previous = await fixture.SendAndReceiveProofAsync();
                await PipeWire.WriteProofAsync(fixture.Server, FrameKind.Challenge, previous, fixture.Token);
                break;
            case "not-ready":
                await fixture.SendAndReceiveProofAsync();
                await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Accepted, fixture.Token);
                break;
            case "rejected":
                await PipeWire.WriteRejectionAsync(fixture.Server, ErrorCode.ACCESS_DENIED, fixture.Token);
                break;
            case "expired-challenge":
                await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Accepted, fixture.Token);
                break;
        }

        Assert.Equal(ErrorCode.ACCESS_DENIED, (await call).Error);
        await fixture.AssertClientClosedAsync();
        fixture.Server.Disconnect();
        // A mistaken reconnect connects to this owned endpoint and cannot turn the new explicit
        // rejection into a pass: the connection itself is also observed.
        var waiting = fixture.Server.WaitForConnectionAsync(fixture.Token);
        try
        {
            Assert.Equal(ErrorCode.ACCESS_DENIED, (await client.ListRootsAsync(new(), fixture.Token)).Error);
            Assert.False(waiting.IsCompleted);
            Assert.False(fixture.Server.IsConnected);
        }
        finally
        {
            await fixture.CancelAsync();
            try { await waiting; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task MissingOwnedEndpointFailsClosed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = new NamedPipeGateway(PipeFixture.UniqueName(), Limits.PairingTime, Limits.ChallengeTime);
        Assert.Equal(ErrorCode.APP_UNAVAILABLE, (await client.ListRootsAsync(new(), timeout.Token)).Error);
        Assert.Equal(ErrorCode.APP_UNAVAILABLE, (await client.ListRootsAsync(new(), timeout.Token)).Error);
    }

    [Fact]
    public async Task AnAuthorizedConnectionThatBreaksIsNotReopened()
    {
        using var fixture = new PipeFixture();
        await using var client = fixture.Client();
        var call = client.ListRootsAsync(new(), fixture.Token);
        await fixture.AwaitHelloAsync();
        await fixture.SendAndReceiveProofAsync();
        await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Ready, fixture.Token);
        _ = await PipeWire.ReadRequestAsync(fixture.Server, 1, fixture.Token);
        fixture.Server.Disconnect();
        Assert.Equal(ErrorCode.APP_UNAVAILABLE, (await call).Error);
        var waiting = fixture.Server.WaitForConnectionAsync(fixture.Token);
        try
        {
            Assert.Equal(ErrorCode.APP_UNAVAILABLE, (await client.ListRootsAsync(new(), fixture.Token)).Error);
            Assert.False(fixture.Server.IsConnected);
        }
        finally
        {
            await fixture.CancelAsync();
            try { await waiting; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task StdioEofCancelsPendingPairingAndClosesTheOwnedPipe()
    {
        using var fixture = new PipeFixture();
        await using var app = fixture.Client();
        await using var stdio = new StdioFixture(app);
        await stdio.InitializeAsync();
        await stdio.SendCallAsync(2, "cleaner_list_roots", new { });
        await fixture.AwaitHelloAsync();
        stdio.CloseInput();
        Assert.Null(await stdio.ReadLineAsync());
        await fixture.AssertClientClosedAsync();
    }

    [Theory]
    [InlineData("""{"sequence":1,"operation":"listRoots","result":{"roots":[],"candidateName":"fake-private"}}""")]
    [InlineData("""{"sequence":1,"operation":"listRoots","result":{"roots":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","label":"D:\\fake-private\\secret"}]}}""")]
    [InlineData("""{"sequence":1,"operation":"listRoots","error":"SYNTHETIC_SECRET"}""")]
    [InlineData("""{"sequence":2,"operation":"listRoots","result":{"roots":[]}}""")]
    [InlineData("""{"sequence":1,"operation":"listRoots","result":{"roots":[]},"error":null}""")]
    [InlineData("""{"sequence":1,"operation":"cancelScan","result":{"roots":[]}}""")]
    [InlineData("""{"sequence":1,"operation":"listRoots","error":"ACCESS_DENIED","rawLog":"fake-private"}""")]
    public async Task InvalidPipeRepliesFailClosedWithoutLeakingPeerData(string body)
    {
        using var fixture = new PipeFixture();
        await using var app = fixture.Client();
        await using var stdio = new StdioFixture(app);
        await stdio.InitializeAsync();
        await stdio.SendCallAsync(2, "cleaner_list_roots", new { });
        await fixture.AwaitHelloAsync();
        var nonce = await fixture.SendAndReceiveProofAsync();
        await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Ready, fixture.Token);
        _ = await PipeWire.ReadRequestAsync(fixture.Server, 1, fixture.Token);
        await fixture.Server.WriteAsync(Frame($$"""{"version":1,"kind":"reply","body":{{body}}}"""), fixture.Token);
        var reply = await stdio.ReadAsync();
        StdioTests.AssertToolError(reply.GetProperty("result"), "APP_UNAVAILABLE");
        Assert.DoesNotContain("fake-private", reply.GetRawText());
        Assert.DoesNotContain(nonce, reply.GetRawText());
        Assert.Equal("", stdio.Diagnostics);
        await fixture.AssertClientClosedAsync();
    }

    [Fact]
    public async Task AuthorizedChannelDoesNotPublishARecyclableCandidate()
    {
        using var fixture = new PipeFixture();
        await using var client = fixture.Client();
        var call = client.ListCandidatesAsync(new(new(TestGateway.ScanId)), fixture.Token);
        await fixture.AwaitHelloAsync();
        await fixture.SendAndReceiveProofAsync();
        await PipeWire.WriteSignalAsync(fixture.Server, FrameKind.Ready, fixture.Token);
        var request = await PipeWire.ReadRequestAsync(fixture.Server, 1, fixture.Token);
        Assert.Equal(Operation.ListCandidates, request.Operation);
        await fixture.Server.WriteAsync(Frame("""
            {"version":1,"kind":"reply","body":{"sequence":1,"operation":"listCandidates","result":{"nextCursor":null,"candidates":[{"id":"cccccccccccccccccccccccccccccccc","estimatedBytes":10,"risk":"low","rule":"dotnet_obj","reason":"inspectionOnly","recyclingAvailable":true}]}}}
            """), fixture.Token);
        Assert.Equal(ErrorCode.APP_UNAVAILABLE, (await call).Error);
        await fixture.AssertClientClosedAsync();
    }

    [Theory]
    [InlineData("""{"version":2,"kind":"request","body":{"sequence":1,"operation":"listRoots","arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":"request","confirm":false,"body":{"sequence":1,"operation":"listRoots","arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":1,"operation":"execute","arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":1,"operation":"listRoots","arguments":{"confirm":false}}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":1,"operation":"listRoots","arguments":{},"nonce":"fake-private"}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":1,"operation":"listRoots","operation":"listRoots","arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":6,"body":{"sequence":1,"operation":0,"arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":3,"operation":"listRoots","arguments":{}}}""")]
    [InlineData("""{"version":1,"kind":"request","body":{"sequence":1,"operation":"startScan","arguments":{"rootIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}}}""")]
    public async Task ContractRejectsUnknownVersionOperationFieldsAndSequence(string frame)
    {
        using var stream = new MemoryStream(Frame(frame));
        await Assert.ThrowsAsync<JsonException>(() => PipeWire.ReadRequestAsync(stream, 1, CancellationToken.None));
    }

    [Fact]
    public async Task IpcSizeIsCheckedFromHeaderBeforeReadingPayload()
    {
        const string signal = """{"version":1,"kind":"hello","body":{}}""";
        using var exact = new MemoryStream(Frame(signal.PadRight(Limits.FrameBytes)));
        await PipeWire.ReadSignalAsync(exact, FrameKind.Hello, CancellationToken.None);
        Assert.Equal(sizeof(uint) + Limits.FrameBytes, exact.Position);

        var header = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Limits.FrameBytes + 1);
        using var tooLarge = new MemoryStream(header);
        await Assert.ThrowsAsync<JsonException>(() => PipeWire.ReadSignalAsync(tooLarge, FrameKind.Hello, CancellationToken.None));
        Assert.Equal(sizeof(uint), tooLarge.Position);
        using var truncated = new MemoryStream(Frame(signal)[..^1]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => PipeWire.ReadSignalAsync(truncated, FrameKind.Hello, CancellationToken.None));
    }

    [Fact]
    public void ContractBoundsResultsBeforeProjection()
    {
        var now = DateTimeOffset.UtcNow;
        var page = Enumerable.Range(1, Limits.PageSize + 1).Select(i => new Candidate(new(i.ToString("x32")), 1,
            CandidateRisk.Low, CandidateRule.DotnetObj, CandidateReason.InspectionOnly, false)).ToArray();
        Assert.True(ContractValidation.IsResult(Operation.ListCandidates, new ListCandidatesResult(page[..^1], null), now));
        Assert.False(ContractValidation.IsResult(Operation.ListCandidates, new ListCandidatesResult(page, null), now));
        var proposal = new PrepareCleanupResult(new(TestGateway.ProposalId), Limits.ProposalIds, 0,
            now.Add(Limits.ProposalLifetime));
        Assert.True(ContractValidation.IsResult(Operation.PrepareCleanup, proposal, now));
        Assert.False(ContractValidation.IsResult(Operation.PrepareCleanup, proposal with { ExpiresAtUtc = now }, now));
        Assert.False(ContractValidation.IsResult(Operation.PrepareCleanup,
            proposal with { ExpiresAtUtc = proposal.ExpiresAtUtc.AddTicks(1) }, now));
        Assert.False(ContractValidation.IsResult(Operation.PrepareCleanup,
            proposal with { SubmittedCount = Limits.ProposalIds + 1 }, now));
    }

    private static byte[] Frame(string json)
    {
        var count = Encoding.UTF8.GetByteCount(json);
        var frame = new byte[count + sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)count);
        Encoding.UTF8.GetBytes(json, frame.AsSpan(sizeof(uint)));
        return frame;
    }

    private sealed class PipeFixture : IDisposable
    {
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        private readonly string name = UniqueName();
        internal PipeFixture() => Server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        internal NamedPipeServerStream Server { get; }
        internal CancellationToken Token => timeout.Token;
        internal static string UniqueName() => $"DevAICleaner.U5.Tests.{Guid.NewGuid():N}";
        internal NamedPipeGateway Client(TimeSpan? pairing = null, TimeSpan? challenge = null) =>
            new(name, pairing ?? Limits.PairingTime, challenge ?? Limits.ChallengeTime);
        internal Task CancelAsync() => timeout.CancelAsync();
        internal async Task AwaitHelloAsync()
        {
            await Server.WaitForConnectionAsync(Token);
            await PipeWire.ReadSignalAsync(Server, FrameKind.Hello, Token);
        }
        internal async Task<string> SendAndReceiveProofAsync()
        {
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(Limits.NonceLength / 2));
            await PipeWire.WriteSignalAsync(Server, FrameKind.Accepted, Token);
            await PipeWire.WriteProofAsync(Server, FrameKind.Challenge, nonce, Token);
            Assert.Equal(nonce, await PipeWire.ReadProofAsync(Server, FrameKind.ChallengeResponse, Token));
            return nonce;
        }

        internal async Task AssertClientClosedAsync() => Assert.Equal(0, await Server.ReadAsync(new byte[1], Token));
        public void Dispose()
        {
            Server.Dispose();
            timeout.Dispose();
        }
    }
}

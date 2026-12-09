using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using Xunit;

namespace DevAICleaner.Mcp.Tests;

public sealed class CleanupRequestContractTests
{
    private static readonly OpaqueId Scan = new(new string('a', Limits.IdLength));
    private static readonly OpaqueId Candidate = new(new string('b', Limits.IdLength));
    private static readonly OpaqueId Session = new(new string('c', Limits.IdLength));
    private static readonly OpaqueId Other = new(new string('d', Limits.IdLength));
    private static readonly OpaqueId Ticket = new(new string('e', Limits.IdLength));
    private static readonly CleanupScope Scope = new(Session, Session, Scan, true, true, [Candidate], []);
    private static readonly CleanupSubmission Submission = new(CleanupAction.Recycle, Scan, [Candidate]);
    private static readonly CleanupStatusQuery Query = new(Ticket);
    private const string Submit = "cleaner_request_cleanup";
    private const string Status = "cleaner_cleanup_request_status";

    [Theory]
    [InlineData("recycle", CleanupAction.Recycle)]
    [InlineData("permanentDelete", CleanupAction.PermanentDelete)]
    public async Task IsolatedSubmissionPreservesExactActionAndIds(string action, CleanupAction expected)
    {
        var call = Assert.IsType<CleanupSubmission>(CleanupRequestAdmission.Parse(
            Submit, StrictJson.Element(new { action, scanId = Scan, candidateIds = new[] { Candidate } })));
        Assert.Equal(expected, call.Action);
        Assert.Equal(Scan, call.ScanId);
        Assert.Equal(new[] { Candidate }, call.CandidateIds.ToArray());
        var scope = Scope with { RecycleCandidates = [Candidate], PermanentCandidates = [Candidate] };

        using var request = new MemoryStream();
        await CleanupRequestWire.WriteRequestAsync(request, 7, call, default);
        request.Position = 0;
        var read = Assert.IsType<CleanupSubmission>(await CleanupRequestWire.ReadRequestAsync(request, 7, default));
        Assert.Equal((expected, Scan, Candidate), (read.Action, read.ScanId, Assert.Single(read.CandidateIds)));
        Assert.True(CleanupRequestAdmission.CanSubmit(scope, read));

        using var reply = new MemoryStream();
        await CleanupRequestWire.WriteReplyAsync(reply, 7, read, new CleanupReceipt(Ticket), default);
        using var receipt = StrictJson.Parse(reply.ToArray().AsMemory(sizeof(uint)));
        Assert.Equal("requestId", Assert.Single(receipt.RootElement.GetProperty("payload").EnumerateObject()).Name);
        reply.Position = 0;
        Assert.Equal(new CleanupReceipt(Ticket), await CleanupRequestWire.ReadReplyAsync(reply, 7, read, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"action\":null")]
    [InlineData(",\"action\":0")]
    [InlineData(",\"action\":\"Recycle\"")]
    [InlineData(",\"action\":\"recycle\",\"confirm\":true")]
    [InlineData(",\"action\":\"recycle\",\"path\":\"C:\\\\private\"")]
    [InlineData(",\"action\":\"recycle\",\"roots\":[]")]
    [InlineData(",\"action\":\"recycle\",\"sessionId\":\"caller\"")]
    [InlineData(",\"action\":\"recycle\",\"action\":\"permanentDelete\"")]
    public void StdioRejectsInvalidOrAuthorizingFields(string extra)
    {
        var json = $$"""{"scanId":"{{Scan.Value}}","candidateIds":["{{Candidate.Value}}"]{{extra}}}""";
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() => CleanupRequestAdmission.Parse(Submit, document.RootElement));
    }

    [Fact]
    public void StdioRejectsUnboundedDuplicateAndMalformedIds()
    {
        foreach (var ids in new[] { Array.Empty<OpaqueId>(), [Candidate, Candidate],
                     Enumerable.Range(1, Limits.ProposalIds + 1).Select(value => new OpaqueId(value.ToString($"x{Limits.IdLength}"))).ToArray() })
        {
            Assert.Throws<JsonException>(() => CleanupRequestAdmission.Parse(Submit,
                StrictJson.Element(new { action = "recycle", scanId = Scan, candidateIds = ids })));
        }
        Assert.Throws<JsonException>(() => CleanupRequestAdmission.Parse(Submit,
            StrictJson.Element(new { action = "recycle", scanId = Scan.Value, candidateIds = new[] { "bad" } })));
        Assert.Throws<JsonException>(() => CleanupRequestAdmission.Parse(Submit,
            StrictJson.Element(new { action = "recycle", scanId = "bad", candidateIds = new[] { Candidate.Value } })));
    }

    [Fact]
    public void SubmissionRequiresLiveOwnCompleteScanAndGrantForEveryCandidate()
    {
        Assert.True(CleanupRequestAdmission.CanSubmit(Scope, Submission));
        foreach (var facts in new[] { null, Scope with { IsLive = false }, Scope with { IsComplete = false },
                     Scope with { ScanOwner = Other }, Scope with { ScanId = Other },
                     Scope with { RecycleCandidates = [] }, Scope with { RecycleCandidates = [Other] } })
            Assert.False(CleanupRequestAdmission.CanSubmit(facts, Submission));
        Assert.False(CleanupRequestAdmission.CanSubmit(Scope, Submission with { Action = CleanupAction.PermanentDelete }));
        Assert.False(CleanupRequestAdmission.CanSubmit(Scope, Submission with { Action = default }));
        Assert.False(CleanupRequestAdmission.CanSubmit(Scope, Submission with { CandidateIds = [Candidate, Other] }));
    }

    [Fact]
    public async Task StatusIsOwnerBoundReadOnlyAndProjectsOnlyAggregateCounts()
    {
        Assert.Equal(Query, CleanupRequestAdmission.Parse(Status, StrictJson.Element(new { requestId = Ticket })));
        var snapshot = new CleanupStatusSnapshot(Session, new CleanupStatus(Ticket, "completed", new(1, 0, 0, 0)));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Scope with { SessionId = Other }, Query, snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Scope with { IsLive = false }, Query, snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Scope, new(Other), snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Scope, Query, null));
        Assert.Equal(snapshot.Status, CleanupRequestAdmission.ReadStatus(Scope, Query, snapshot));
        Assert.Equal(snapshot.Status, CleanupRequestAdmission.ReadStatus(Scope, Query, snapshot));

        using var request = new MemoryStream();
        await CleanupRequestWire.WriteRequestAsync(request, 2, Query, default);
        request.Position = 0;
        Assert.Equal(Query, await CleanupRequestWire.ReadRequestAsync(request, 2, default));

        using var reply = new MemoryStream();
        await CleanupRequestWire.WriteReplyAsync(reply, 2, Query, snapshot.Status, default);
        using var json = StrictJson.Parse(reply.ToArray().AsMemory(sizeof(uint)));
        Assert.Equal(new[] { "counts", "requestId", "state" },
            json.RootElement.GetProperty("payload").EnumerateObject().Select(member => member.Name).Order().ToArray());
        reply.Position = 0;
        Assert.Equal(snapshot.Status, await CleanupRequestWire.ReadReplyAsync(reply, 2, Query, default));
        reply.Position = 0;
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(reply, 2, new CleanupStatusQuery(Other), default));
    }

    [Theory]
    [InlineData(1, 5, "request", "cleaner_cleanup_request_status")]
    [InlineData(3, 5, "request", "cleaner_cleanup_request_status")]
    [InlineData(2, 6, "request", "cleaner_cleanup_request_status")]
    [InlineData(2, 5, "reply", "cleaner_cleanup_request_status")]
    [InlineData(2, 5, "request", "cleaner_execute_cleanup")]
    public async Task DraftWireRejectsOtherVersionsWrongSequenceDirectionOrOperation(int version, int sequence,
        string kind, string operation)
    {
        using var frame = Frame($$$"""{"version":{{{version}}},"sequence":{{{sequence}}},"kind":"{{{kind}}}","operation":"{{{operation}}}","payload":{"requestId":"{{{Ticket.Value}}}"}}""");
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadRequestAsync(frame, 5, default));
    }

    [Fact]
    public async Task ClosedFrameSizeBeforeBodyAndCorrelatedReplies()
    {
        var header = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Limits.FrameBytes + 1);
        using var oversized = new MemoryStream(header);
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadRequestAsync(oversized, 1, default));
        Assert.Equal(sizeof(uint), oversized.Position);

        using var wrong = Frame($$$"""{"version":2,"sequence":1,"kind":"reply","operation":"{{{Submit}}}","payload":{"requestId":"{{{Ticket.Value}}}","confirmed":true}}""");
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(wrong, 1, Submission, default));
        using var mismatched = Frame($$$"""{"version":2,"sequence":1,"kind":"reply","operation":"{{{Submit}}}","payload":{"requestId":"{{{Ticket.Value}}}"}}""");
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(mismatched, 1, Query, default));
        using var invalid = Frame($$$$"""{"version":2,"sequence":1,"kind":"reply","operation":"{{{{Status}}}}","payload":{"requestId":"{{{{Ticket.Value}}}}","state":"completed","counts":{"succeeded":{{{{Limits.ProposalIds + 1}}}},"omitted":0,"failed":0,"notProcessed":0}}}""");
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(invalid, 1, Query, default));
    }

    [Fact]
    public async Task V1StillRefusesDraftEvenIfCalledDirectly()
    {
        foreach (var name in new[] { Submit, Status })
        {
            Assert.DoesNotContain(Tools.List(), tool => tool.Name == name);
            Assert.Equal(ErrorCode.INVALID_ARGUMENT, Tools.ValidateCall(name, StrictJson.Element(new { }), out var args));
            Assert.Null(args);
        }
        using var draft = Frame("""
            {"version":2,"kind":"request","body":{"sequence":1,"operation":"listRoots","arguments":{}}}
            """);
        await Assert.ThrowsAsync<JsonException>(() => PipeWire.ReadRequestAsync(draft, 1, default));
    }

    private static MemoryStream Frame(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var frame = new byte[sizeof(uint) + bytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)bytes.Length);
        bytes.CopyTo(frame, sizeof(uint));
        return new MemoryStream(frame);
    }
}

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using Xunit;

namespace DevAICleaner.Mcp.Tests;

public sealed class IndependentCleanupDraft
{
    private const string Submit = "cleaner_request_cleanup", Status = "cleaner_cleanup_request_status";
    private const string Scan = "ab0123456789ab0123456789ab012345", Ticket = "cd0123456789cd0123456789cd012345";
    private static readonly OpaqueId Owner = new("11111111111111111111111111111111");
    private static readonly OpaqueId Stranger = new("22222222222222222222222222222222");
    private static readonly OpaqueId First = new("33333333333333333333333333333333");
    private static readonly OpaqueId Last = new("44444444444444444444444444444444");
    private static readonly CleanupStatusQuery Query = new(new(Ticket));
    private static readonly CleanupScope Grant = new(Owner, Owner, new(Scan), true, true, [First, Last], [Last]);
    private const string CompleteCounts = """{"succeeded":196,"omitted":1,"failed":2,"notProcessed":1}""";

    [Fact]
    public async Task ActionAndEveryCandidateMustMatchTheLiveCompleteOwnedScanAndActionGrant()
    {
        using var recycle = Frame(Envelope(Submit, Fields("recycle", [First.Value, Last.Value])));
        using var delete = Frame(Envelope(Submit, Fields("permanentDelete", [Last.Value])));
        var r = Assert.IsType<CleanupSubmission>(await CleanupRequestWire.ReadRequestAsync(recycle, 9, default));
        var d = Assert.IsType<CleanupSubmission>(await CleanupRequestWire.ReadRequestAsync(delete, 9, default));
        Assert.Equal((CleanupAction.Recycle, new OpaqueId(Scan)), (r.Action, r.ScanId));
        Assert.Equal(new[] { First, Last }, r.CandidateIds.ToArray());
        Assert.Equal((CleanupAction.PermanentDelete, Last), (d.Action, Assert.Single(d.CandidateIds)));
        Assert.True(CleanupRequestAdmission.CanSubmit(Grant, r));
        Assert.True(CleanupRequestAdmission.CanSubmit(Grant, d));
        foreach (var other in new[] { null, Grant with { IsLive = false }, Grant with { IsComplete = false },
                     Grant with { SessionId = Stranger }, Grant with { ScanOwner = Stranger },
                     Grant with { SessionId = default, ScanOwner = default }, Grant with { ScanId = Stranger },
                     Grant with { PermanentCandidates = default }, Grant with { PermanentCandidates = [First] } })
            Assert.False(CleanupRequestAdmission.CanSubmit(other, d));
        Assert.False(CleanupRequestAdmission.CanSubmit(Grant, d with { CandidateIds = [Last, First] }));
        Assert.False(CleanupRequestAdmission.CanSubmit(Grant with { RecycleCandidates = [], PermanentCandidates = [First, Last] }, r));
        Assert.True(CleanupRequestAdmission.CanSubmit(Grant, d));
    }

    [Fact]
    public void LiteralArgumentsRejectOutsideShapeAndEnforceBothEdgesOfTheIdBound()
    {
        var ids = Enumerable.Range(1, 201).Select(i => i.ToString("x32")).ToArray();
        var valid = Fields("recycle", ids[..200]);
        var admitted = Assert.IsType<CleanupSubmission>(Parse(Submit, valid));
        Assert.Equal(ids[..200], admitted.CandidateIds.Select(id => id.Value).ToArray());
        foreach (var invalid in new[] { Fields("recycle", ids), Fields("recycle", []),
                     Fields("recycle", [First.Value, First.Value]), Fields("recycle", ["C:\\synthetic"]),
                     Fields("recycle", [First.Value.ToUpperInvariant().Replace('3', 'A')]),
                     Fields("recycle", [First.Value]).Replace(Scan, "short"), valid.Replace("\"action\":\"recycle\",", ""),
                     valid.Replace("\"recycle\"", "null"), valid.Replace("\"recycle\"", "1"), valid.Replace("recycle", "Recycle"),
                     valid.Replace("\"action\"", "\"Action\""), valid.Insert(1, "\"acti\\u006fn\":\"recycle\","),
                     "{}", "[]", "null" })
            Assert.Throws<JsonException>(() => Parse(Submit, invalid));
        foreach (var extra in new[] { "\"path\":\"C:\\\\synthetic\"", "\"roots\":[]", "\"rootIds\":[]",
                     "\"permission\":true", "\"confirm\":true", "\"expiresAt\":0", "\"sessionId\":\"caller\"" })
        {
            Assert.Throws<JsonException>(() => Parse(Submit, valid.Insert(1, extra + ",")));
            Assert.Throws<JsonException>(() => Parse(Status, TicketFields().Insert(1, extra + ",")));
        }
        Assert.Equal(Query, Parse(Status, TicketFields()));
        Assert.Throws<JsonException>(() => Parse(Status, "{}"));
        Assert.Throws<JsonException>(() => Parse(Status, """{"requestId":null}"""));
        Assert.Throws<JsonException>(() => Parse("cleaner_confirm_cleanup", TicketFields()));
    }

    [Fact]
    public async Task StatusIsOwnerOnlyAndReceiptAndStatusHaveExactNonAuthorizingFields()
    {
        var snapshot = new CleanupStatusSnapshot(Owner, new(Query.RequestId, "completed", new(196, 1, 2, 1)));
        Assert.Null(CleanupRequestAdmission.ReadStatus(null, Query, snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant with { SessionId = Stranger }, Query, snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant with { IsLive = false }, Query, snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant with { SessionId = default }, Query, snapshot with { SessionId = default }));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant, new(First), snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant, new(default(OpaqueId)), snapshot));
        Assert.Null(CleanupRequestAdmission.ReadStatus(Grant, Query, null));
        var own = Grant with { IsComplete = false, ScanOwner = Stranger, RecycleCandidates = [], PermanentCandidates = [] };
        var first = Assert.IsType<CleanupStatus>(CleanupRequestAdmission.ReadStatus(own, Query, snapshot));
        Assert.Equal(first, CleanupRequestAdmission.ReadStatus(own, Query, snapshot));
        Assert.Equal(new CleanupCounts(196, 1, 2, 1), first.Counts);

        using var encoded = new MemoryStream();
        await CleanupRequestWire.WriteReplyAsync(encoded, 9, Query, first, default);
        using var raw = ReadPayload(encoded);
        var payload = raw.RootElement.GetProperty("payload");
        Assert.Equal(new[] { "counts", "requestId", "state" }, payload.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(new[] { "failed", "notProcessed", "omitted", "succeeded" },
            payload.GetProperty("counts").EnumerateObject().Select(p => p.Name).Order().ToArray());
        using var literal = Frame(Envelope(Status, StatusFields("completed", CompleteCounts), "reply"));
        Assert.Equal(first, await CleanupRequestWire.ReadReplyAsync(literal, 9, Query, default));
        foreach (var state in new[] { "pending", "expired", "rejected" })
        {
            using var pending = Frame(Envelope(Status, StatusFields(state, "null"), "reply"));
            Assert.Equal(new CleanupStatus(Query.RequestId, state, null),
                await CleanupRequestWire.ReadReplyAsync(pending, 9, Query, default));
        }

        var call = new CleanupSubmission(CleanupAction.PermanentDelete, new(Scan), [Last]);
        using var ack = new MemoryStream();
        await CleanupRequestWire.WriteReplyAsync(ack, 9, call, new CleanupReceipt(Query.RequestId), default);
        using var ackJson = ReadPayload(ack);
        var id = Assert.Single(ackJson.RootElement.GetProperty("payload").EnumerateObject());
        Assert.Equal(("requestId", Ticket), (id.Name, id.Value.GetString()));
        using var literalAck = Frame(Envelope(Submit, TicketFields(), "reply"));
        Assert.Equal(new CleanupReceipt(Query.RequestId), await CleanupRequestWire.ReadReplyAsync(literalAck, 9, call, default));
        using var extras = Frame(Envelope(Submit, TicketFields().Insert(1, "\"approved\":true,"), "reply"));
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(extras, 9, call, default));
    }

    [Fact]
    public async Task StrictRepliesRejectMismatchesAndInvalidAggregatePayloads()
    {
        foreach (var invalid in new[] { Envelope(Status, StatusFields("completed", CompleteCounts), "reply", sequence: 10),
                     Envelope(Status, StatusFields("completed", CompleteCounts), "request"),
                     Envelope(Submit, StatusFields("completed", CompleteCounts), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts).Replace(Ticket, First.Value), "reply"),
                     Envelope(Status, StatusFields("completed", "null"), "reply"),
                     Envelope(Status, StatusFields("pending", CompleteCounts), "reply"),
                     Envelope(Status, StatusFields("approved", "null"), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts.Replace("196", "197")), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts.Replace("196", "2147483647")), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts.Replace("\"omitted\":1,", "")), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts.Replace("196", "-1")), "reply"),
                     Envelope(Status, StatusFields("completed", """{"succeeded":0,"omitted":0,"failed":0,"notProcessed":0}"""), "reply"),
                     Envelope(Status, StatusFields("pending", "null").Replace(",\"counts\":null", ""), "reply"),
                     Envelope(Status, StatusFields("completed", CompleteCounts.Insert(1, "\"path\":\"synthetic\",")), "reply") })
        {
            using var frame = Frame(invalid);
            await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadReplyAsync(frame, 9, Query, default));
        }
    }

    [Fact]
    public async Task TypedDefaultsFailBeforeAFrameIsWritten()
    {
        var call = new CleanupSubmission(CleanupAction.Recycle, new(Scan), [First]);
        using var sink = new MemoryStream();
        foreach (var invalid in new CleanupCall[] { call with { Action = default }, call with { Action = (CleanupAction)42 },
                     call with { ScanId = default }, call with { CandidateIds = default }, call with { CandidateIds = [default] },
                     call with { CandidateIds = [First, First] }, new CleanupStatusQuery(default(OpaqueId)) })
        {
            Assert.False(CleanupRequestContract.IsValid(invalid));
            await Assert.ThrowsAsync<JsonException>(async () => await CleanupRequestWire.WriteRequestAsync(sink, 9, invalid, default));
        }
        await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.WriteRequestAsync(sink, 0, call, default));
        await Assert.ThrowsAsync<JsonException>(async () => await CleanupRequestWire.WriteReplyAsync(sink, 9, call, new CleanupReceipt(default(OpaqueId)), default));
        await Assert.ThrowsAsync<JsonException>(async () => await CleanupRequestWire.WriteReplyAsync(sink, 9, Query, new CleanupReceipt(Query.RequestId), default));
        await Assert.ThrowsAsync<JsonException>(async () => await CleanupRequestWire.WriteReplyAsync(sink, 9, Query, new CleanupStatus(First, "pending", null), default));
        Assert.Equal(0L, sink.Length);
    }

    [Fact]
    public async Task LiteralVersionsEnvelopesAndFrameBoundsAreSeparated()
    {
        const string old = """{"version":1,"kind":"request","body":{"sequence":9,"operation":"listRoots","arguments":{}}}""";
        using var legacy = Frame(old);
        Assert.Equal(Operation.ListRoots, (await PipeWire.ReadRequestAsync(legacy, 9, default)).Operation);
        using var draft = Frame(Envelope(Status, TicketFields()));
        await Assert.ThrowsAsync<JsonException>(() => PipeWire.ReadRequestAsync(draft, 9, default));
        using var oldShapeNewVersion = Frame(old.Replace("\"version\":1", "\"version\":2"));
        await Assert.ThrowsAsync<JsonException>(() => PipeWire.ReadRequestAsync(oldShapeNewVersion, 9, default));
        foreach (var invalid in new[] { old, Envelope(Status, TicketFields(), version: 1), Envelope(Status, TicketFields(), version: 3),
                     Envelope(Status, TicketFields(), sequence: 0), Envelope(Status, TicketFields(), sequence: 8),
                     Envelope(Status, TicketFields()).Insert(1, "\"sessionId\":\"caller\","),
                     Envelope(Status, TicketFields()).Insert(1, "\"versi\\u006fn\":2,"),
                     Envelope("cleaner_execute_cleanup", TicketFields()), Envelope(Status, "null") })
        {
            using var frame = Frame(invalid);
            await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadRequestAsync(frame, 9, default));
        }
        foreach (var size in new uint[] { 0, 65537, uint.MaxValue })
        {
            var prefix = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, size);
            using var frame = new MemoryStream(prefix);
            await Assert.ThrowsAsync<JsonException>(() => CleanupRequestWire.ReadRequestAsync(frame, 9, default));
            Assert.Equal(4L, frame.Position);
        }
        using var truncated = new MemoryStream(Frame(Envelope(Status, TicketFields())).ToArray()[..^1]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => CleanupRequestWire.ReadRequestAsync(truncated, 9, default));
    }

    private static string Fields(string action, string[] ids) =>
        $$"""{"action":"{{action}}","scanId":"{{Scan}}","candidateIds":{{JsonSerializer.Serialize(ids)}}}""";
    private static string TicketFields() => "{\"requestId\":\"" + Ticket + "\"}";
    private static string StatusFields(string state, string counts) =>
        $$"""{"requestId":"{{Ticket}}","state":"{{state}}","counts":{{counts}}}""";
    private static string Envelope(string operation, string payload, string kind = "request", int sequence = 9, int version = 2) =>
        $$"""{"version":{{version}},"sequence":{{sequence}},"kind":"{{kind}}","operation":"{{operation}}","payload":{{payload}}}""";
    private static CleanupCall Parse(string operation, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CleanupRequestContract.ReadArguments(operation, doc.RootElement);
    }
    private static MemoryStream Frame(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var bytes = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)payload.Length);
        payload.CopyTo(bytes, 4);
        return new(bytes);
    }
    private static JsonDocument ReadPayload(MemoryStream stream)
    {
        var bytes = stream.ToArray();
        Assert.Equal((uint)(bytes.Length - 4), BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        return JsonDocument.Parse(bytes.AsMemory(4));
    }
}

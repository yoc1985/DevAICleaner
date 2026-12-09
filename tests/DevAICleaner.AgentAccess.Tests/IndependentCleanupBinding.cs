using System.Collections.Immutable;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed class IndependentCleanupBinding
{
    private const CleanupAction Action = CleanupAction.PermanentDelete;
    private static readonly OpaqueId ScanId = Id('1'), A = Id('2'), B = Id('3'), ReceiptId = Id('4');
    private static readonly CleanupSubmission Call = new(Action, ScanId, [B, A]);
    private static readonly CleanupWindow Long = new(0, TimeSpan.FromMinutes(40));

    [Fact]
    public void EveryRequestedCandidateRequiresExactTrustedFactsAndCorrectAction()
    {
        var (store, _, facts) = Fixture();
        var observation = facts.Candidates[A];
        var root = observation.Root;
        var equalRoot = new CleanupRootBinding(facts.Scope, root.Slot);
        var key = (root, Action);
        var wrongRoot = new CleanupRootBinding(facts.Scope, Limits.SharedRoots);
        Assert.Null(store.Prepare(null, Call));
        foreach (var bad in new[]
        {
            facts with { Owner = null! }, facts with { Scan = null! }, facts with { Scope = null! },
            facts with { Policy = null! }, facts with { GrantRevision = null! },
            facts with { Candidates = null! }, facts with { Grants = null! },
            facts with { Owner = new object() }, facts with { Scan = new object() },
            facts with { Scope = new object() }, facts with { Policy = new object() },
            facts with { Complete = false }, facts with { Connected = false }, facts with { ScanId = Id('5') },
            facts with { Candidates = facts.Candidates.Remove(A) },
            facts with { Candidates = facts.Candidates.SetItem(A, new(A, facts.Scan, root, null!)) },
            facts with { Candidates = facts.Candidates.SetItem(A, new(A, facts.Scan, null!, observation.Evidence)) },
            facts with { Candidates = facts.Candidates.SetItem(A, new(B, facts.Scan, root, observation.Evidence)) },
            facts with { Candidates = facts.Candidates.SetItem(A, new(A, facts.Scan, equalRoot, observation.Evidence)) },
            facts with
            {
                Candidates = facts.Candidates.SetItem(A, new(A, facts.Scan, wrongRoot, observation.Evidence)),
                Grants = facts.Grants.Add((wrongRoot, Action), new(facts.Owner, facts.Policy, wrongRoot, Action, Long))
            },
            facts with { Grants = facts.Grants.Remove(key) },
            facts with { Grants = facts.Grants.SetItem(key, new(facts.Owner, facts.Policy, equalRoot, Action, Long)) },
            facts with { Grants = facts.Grants.SetItem(key, new(facts.Owner, facts.Policy, root, CleanupAction.Recycle, Long)) },
            facts with { ScanWindow = new(0, TimeSpan.Zero) },
            facts with { SessionWindow = new(TimeSpan.FromMinutes(6).Ticks, Long.Lifetime) }
        })
            Assert.Null(store.Prepare(bad, Call));

        foreach (var malformed in new[]
        {
            Call with { Action = default }, Call with { Action = (CleanupAction)99 },
            Call with { ScanId = default }, Call with { CandidateIds = default },
            Call with { CandidateIds = [] }, Call with { CandidateIds = [default] },
            Call with { CandidateIds = [A, A] }, Call with { CandidateIds = [Id('9')] },
            Call with { CandidateIds = [.. Enumerable.Repeat(A, Limits.ProposalIds + 1)] }
        })
            Assert.Null(store.Prepare(facts, malformed));
        Assert.Null(store.Prepare(facts, Call with { Action = CleanupAction.Recycle }));
        Assert.Null(store.ReadPending(facts));
        Assert.NotNull(store.Prepare(facts, Call));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("observation")]
    [InlineData("grant")]
    [InlineData("revision")]
    [InlineData("owner")]
    [InlineData("scan")]
    [InlineData("policy")]
    [InlineData("scope")]
    [InlineData("missing")]
    public void NewFactsRetireBothAPreparationAndAReceipt(string part)
    {
        var (store, _, original) = Fixture();
        var old = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(original, Call));
        var changed = Replace(original, part);
        Assert.Null(store.Publish(old, changed, ScanScopeStatus.Success, ReceiptId));
        Assert.Null(store.Publish(old, original, ScanScopeStatus.Success, ReceiptId));

        var next = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(original, Call));
        Assert.NotNull(store.Publish(next, original, ScanScopeStatus.Success, ReceiptId));
        Assert.Null(store.ReadPending(changed));
        Assert.Null(store.ReadPending(original));
    }

    [Fact]
    public void NoForeignCanceledOrSupersededCompletionCanConsumeTheCurrentTicket()
    {
        var (store, clock, facts) = Fixture();
        var another = new AgentCleanupRequests(clock);
        var foreign = Assert.IsType<AgentCleanupRequests.Preparation>(another.Prepare(facts, Call));
        var canceled = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Call));
        store.Invalidate();
        var superseded = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Call));
        var changed = Replace(facts, "root")!;
        var current = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(changed, Call));
        foreach (var old in new[] { foreign, canceled, superseded })
            Assert.Null(store.Publish(old, facts, ScanScopeStatus.Success, ReceiptId));
        Assert.Null(store.ReadPending(changed));
        var receipt = Assert.IsType<CleanupReceipt>(store.Publish(current, changed with { }, ScanScopeStatus.Success, ReceiptId));
        Assert.Equal($"{{\"requestId\":\"{ReceiptId.Value}\"}}", StrictJson.Element(receipt).GetRawText());
        Assert.Null(store.Publish(current, changed, ScanScopeStatus.Success, ReceiptId));
        Assert.Same(receipt, store.ReadPending(changed));
        Assert.Null(store.Prepare(changed, Call));
        store.Invalidate();
        Assert.Null(store.ReadPending(changed));
        Assert.Null(store.Publish(current, changed, ScanScopeStatus.Success, ReceiptId));
    }

    [Fact]
    public void FailureOrMalformedReceiptConsumesOnlyItsTicketAndCannotBeRetried()
    {
        var (store, _, facts) = Fixture();
        foreach (var completion in Enum.GetValues<ScanScopeStatus>()
            .Where(s => s != ScanScopeStatus.Success).Select(s => (s, ReceiptId))
            .Append(((ScanScopeStatus)99, ReceiptId))
            .Append((ScanScopeStatus.Success, new OpaqueId("../not-an-id"))))
        {
            var ticket = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Call));
            Assert.Null(store.Publish(ticket, facts, completion.Item1, completion.Item2));
            Assert.Null(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
            Assert.Null(store.ReadPending(facts));
        }
        Assert.NotNull(store.Prepare(facts, Call));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("session")]
    [InlineData("scan")]
    [InlineData("scope")]
    [InlineData("grant A")]
    [InlineData("grant B")]
    public void DelayedPublicationAndReadsUseEarliestOriginalMonotonicDeadline(string boundary)
    {
        var (store, clock, facts) = Fixture();
        var shortWindow = new CleanupWindow(TimeSpan.FromMinutes(2).Ticks, TimeSpan.FromMinutes(5));
        var expires = TimeSpan.FromMinutes(boundary == "request" ? 15 : 7).Ticks;
        facts = boundary switch
        {
            "session" => facts with { SessionWindow = shortWindow },
            "scan" => facts with { ScanWindow = shortWindow },
            "scope" => facts with { ScopeWindow = shortWindow },
            "grant A" => ChangeGrant(facts, A, shortWindow),
            "grant B" => ChangeGrant(facts, B, shortWindow),
            _ => facts
        };
        var before = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Call));
        var lateStore = new AgentCleanupRequests(clock);
        var late = Assert.IsType<AgentCleanupRequests.Preparation>(lateStore.Prepare(facts, Call));
        clock.Now = expires - 1;
        Assert.NotNull(store.Publish(before, facts, ScanScopeStatus.Success, ReceiptId));
        Assert.NotNull(store.ReadPending(facts));
        Assert.NotNull(store.ReadPending(facts));
        clock.Now = expires;
        Assert.Null(store.ReadPending(facts));
        Assert.Null(lateStore.Publish(late, facts, ScanScopeStatus.Success, ReceiptId));
        Assert.Null(lateStore.ReadPending(facts));
        Assert.Null(lateStore.Publish(late, facts, ScanScopeStatus.Success, ReceiptId));
    }

    [Fact]
    public void ExtendedHostWindowsDoNotRenewAnExistingPreparationOrReceipt()
    {
        var (store, _, original) = Fixture();
        foreach (var extended in new[]
        {
            original with { SessionWindow = Longer() },
            original with { ScanWindow = Longer() },
            original with { ScopeWindow = Longer() },
            ChangeGrant(original, A, Longer()),
            ChangeGrant(original, B, Longer())
        })
        {
            var before = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(original, Call));
            Assert.Null(store.Publish(before, extended, ScanScopeStatus.Success, ReceiptId));
            var next = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(original, Call));
            Assert.NotNull(store.Publish(next, original, ScanScopeStatus.Success, ReceiptId));
            Assert.Null(store.ReadPending(extended));
            Assert.Null(store.ReadPending(original));
        }
        static CleanupWindow Longer() => Long with { Lifetime = Long.Lifetime + TimeSpan.FromMinutes(1) };
    }

    private static CleanupRequestFacts? Replace(CleanupRequestFacts f, string part)
    {
        var o = f.Candidates[A];
        var root = new CleanupRootBinding(f.Scope, o.Root.Slot);
        return part switch
        {
            "root" => f with
            {
                Candidates = f.Candidates.SetItem(A, new(A, f.Scan, root, o.Evidence)),
                Grants = f.Grants.Remove((o.Root, Action)).Add((root, Action), new(f.Owner, f.Policy, root, Action, Long))
            },
            "observation" => f with { Candidates = f.Candidates.SetItem(A, new(A, f.Scan, o.Root, o.Evidence)) },
            "grant" => ChangeGrant(f, A, Long),
            "revision" => f with { GrantRevision = new object() },
            "owner" => f with { Owner = new object() },
            "scan" => f with { Scan = new object() },
            "policy" => f with { Policy = new object() },
            "scope" => f with { Scope = new object() },
            "missing" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
    }

    private static CleanupRequestFacts ChangeGrant(CleanupRequestFacts f, OpaqueId id, CleanupWindow window)
    {
        var root = f.Candidates[id].Root;
        return f with { Grants = f.Grants.SetItem((root, Action), new(f.Owner, f.Policy, root, Action, window)) };
    }

    private static (AgentCleanupRequests Store, ProbeClock Clock, CleanupRequestFacts Facts) Fixture()
    {
        var clock = new ProbeClock { Now = TimeSpan.FromMinutes(5).Ticks };
        var owner = new object();
        var scope = new object();
        var scan = new object();
        var policy = new object();
        var first = new CleanupRootBinding(scope, 3);
        var second = new CleanupRootBinding(scope, 7);
        var candidates = ImmutableDictionary<OpaqueId, CleanupSourceCandidate>.Empty
            .Add(A, new(A, scan, first, new object())).Add(B, new(B, scan, second, new object()));
        var grants = ImmutableDictionary<(CleanupRootBinding, CleanupAction), CleanupSourceGrant>.Empty
            .Add((first, Action), new(owner, policy, first, Action, Long))
            .Add((second, Action), new(owner, policy, second, Action, Long))
            .Add((first, CleanupAction.Recycle), new(owner, policy, first, CleanupAction.Recycle, Long));
        return (new(clock), clock, new(owner, scan, scope, policy, new object(), ScanId,
            true, true, Long, Long, Long, candidates, grants));
    }

    private static OpaqueId Id(char value) => new(new string(value, Limits.IdLength));

    private sealed class ProbeClock : TimeProvider
    {
        internal long Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("No wall clock in this probe.");
    }
}

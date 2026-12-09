using System.Collections.Immutable;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed class CleanupRequestBindingTests
{
    private static readonly OpaqueId Scan = new(new string('a', Limits.IdLength));
    private static readonly OpaqueId First = new(new string('b', Limits.IdLength));
    private static readonly OpaqueId Second = new(new string('c', Limits.IdLength));
    private static readonly OpaqueId ReceiptId = new(new string('d', Limits.IdLength));
    private static readonly OpaqueId OtherScan = new(new string('e', Limits.IdLength));
    private static readonly CleanupSubmission Recycle = new(CleanupAction.Recycle, Scan, [First, Second]);

    [Theory]
    [InlineData(CleanupAction.Recycle)]
    [InlineData(CleanupAction.PermanentDelete)]
    public void PublicationRecordsOneReceiptButNoPermissionToAct(CleanupAction action)
    {
        var (store, _, facts) = Fixture(action);
        var call = Recycle with { Action = action };
        var ticket = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, call));
        Assert.Null(store.ReadPending(facts));
        Assert.Null(store.Prepare(facts, call));
        var receipt = Assert.IsType<CleanupReceipt>(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
        Assert.Equal(ReceiptId, receipt.RequestId);
        Assert.Equal("requestId", Assert.Single(StrictJson.Element(receipt).EnumerateObject()).Name);
        Assert.Equal(receipt, store.ReadPending(facts));
        Assert.Null(store.Prepare(facts, call));
        Assert.Null(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
    }

    [Fact]
    public void InspectionOrMatchingActionForOnlyOneRootNeverGrantsAdmission()
    {
        var (store, _, facts) = Fixture();
        var first = facts.Candidates[First];
        var second = facts.Candidates[Second];
        var grantKey = (second.Root, CleanupAction.Recycle);
        var foreignScope = new CleanupRootBinding(new object(), second.Root.Slot);
        Assert.Null(store.Prepare(null, Recycle));
        foreach (var unqualified in new[]
        {
            facts with { Grants = facts.Grants.Clear() },
            facts with { Candidates = facts.Candidates.Clear() },
            facts with { Grants = facts.Grants.Remove(grantKey) },
            facts with { Connected = false },
            facts with { Complete = false },
            facts with { ScanId = OtherScan },
            facts with { Owner = new object() },
            facts with { Scan = new object() },
            facts with { Policy = new object() },
            facts with { Candidates = facts.Candidates.SetItem(Second, first) },
            facts with { Candidates = facts.Candidates.SetItem(Second, new(Second, facts.Scan, foreignScope, second.Evidence)) },
            facts with { Candidates = facts.Candidates.SetItem(Second,
                new(Second, facts.Scan, new(facts.Scope, second.Root.Slot), second.Evidence)) }
        })
            Assert.Null(store.Prepare(unqualified, Recycle));
        Assert.Null(store.Prepare(facts, Recycle with { Action = CleanupAction.PermanentDelete }));
        Assert.Null(store.Prepare(facts, Recycle with { CandidateIds = [First, First] }));
        Assert.Null(store.ReadPending(facts));
        Assert.NotNull(store.Prepare(facts, Recycle));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("session")]
    [InlineData("scan")]
    [InlineData("scope")]
    [InlineData("first-grant")]
    [InlineData("second-grant")]
    public void EarliestDeadlineIsInclusiveAndReadsDoNotRenewIt(string kind)
    {
        var (store, clock, facts) = Fixture();
        var limit = kind == "request" ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(3);
        var window = new CleanupWindow(0, limit);
        var key = (facts.Candidates[kind == "first-grant" ? First : Second].Root, CleanupAction.Recycle);
        facts = kind switch
        {
            "session" => facts with { SessionWindow = window },
            "scan" => facts with { ScanWindow = window },
            "scope" => facts with { ScopeWindow = window },
            "first-grant" or "second-grant" => facts with
                { Grants = facts.Grants.SetItem(key, new(facts.Owner, facts.Policy, key.Item1, key.Item2, window)) },
            _ => facts
        };
        var ticket = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
        clock.Advance(TimeSpan.FromMinutes(1));
        var receipt = Assert.IsType<CleanupReceipt>(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
        clock.Advance(limit - TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.Equal(receipt, store.ReadPending(facts));
        Assert.Equal(receipt, store.ReadPending(facts));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(store.ReadPending(facts));
        Assert.Null(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
    }

    [Fact]
    public void ReplacementWhileValidatingNeverPublishesOrClearsTheNewPreparation()
    {
        foreach (var kind in new[] { "owner", "scan", "scope", "policy", "revision", "candidate", "grant", "deadline" })
        {
            var (store, _, facts) = Fixture();
            var old = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
            var key = (facts.Candidates[First].Root, CleanupAction.Recycle);
            var changed = kind switch
            {
                "owner" => facts with { Owner = new object() },
                "scan" => facts with { Scan = new object() },
                "scope" => facts with { Scope = new object() },
                "policy" => facts with { Policy = new object() },
                "revision" => facts with { GrantRevision = new object() },
                "candidate" => facts with { Candidates = facts.Candidates.SetItem(First,
                    new(First, facts.Scan, key.Item1, facts.Candidates[First].Evidence)) },
                "grant" => facts with { Grants = facts.Grants.SetItem(key,
                    new(facts.Owner, facts.Policy, key.Item1, key.Item2, facts.Grants[key].Window)) },
                _ => facts with { ScanWindow = facts.ScanWindow with { Lifetime = TimeSpan.FromMinutes(40) } }
            };
            Assert.Null(store.Publish(old, changed, ScanScopeStatus.Success, ReceiptId));
            Assert.Null(store.ReadPending(changed));
            var next = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
            Assert.Null(store.Publish(old, facts, ScanScopeStatus.Success, ReceiptId));
            Assert.NotNull(store.Publish(next, facts, ScanScopeStatus.Success, ReceiptId));
        }

        var (replaced, _, original) = Fixture();
        var previous = Assert.IsType<AgentCleanupRequests.Preparation>(replaced.Prepare(original, Recycle));
        var current = original with { GrantRevision = new object() };
        var replacement = Assert.IsType<AgentCleanupRequests.Preparation>(replaced.Prepare(current, Recycle));
        Assert.Null(replaced.Publish(previous, original, ScanScopeStatus.Success, ReceiptId));
        Assert.NotNull(replaced.Publish(replacement, current, ScanScopeStatus.Success, ReceiptId));
    }

    [Fact]
    public void RetirementNonSuccessAndLateValidationLeaveNoReceipt()
    {
        var (store, clock, facts) = Fixture();
        foreach (var status in Enum.GetValues<ScanScopeStatus>().Where(status => status != ScanScopeStatus.Success))
        {
            var ticket = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
            Assert.Null(store.Publish(ticket, facts, status, ReceiptId));
            Assert.Null(store.ReadPending(facts));
            Assert.Null(store.Publish(ticket, facts, ScanScopeStatus.Success, ReceiptId));
        }
        var retired = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
        store.Invalidate();
        Assert.Null(store.Publish(retired, facts, ScanScopeStatus.Success, ReceiptId));
        var malformed = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
        Assert.Null(store.Publish(malformed, facts, ScanScopeStatus.Success, default));
        Assert.Null(store.ReadPending(facts));
        var expired = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(store.Publish(expired, facts, ScanScopeStatus.Success, ReceiptId));
        var valid = Assert.IsType<AgentCleanupRequests.Preparation>(store.Prepare(facts, Recycle));
        Assert.NotNull(store.Publish(valid, facts, ScanScopeStatus.Success, ReceiptId));
        Assert.Null(store.ReadPending(facts with { GrantRevision = new object() }));
        Assert.Null(store.ReadPending(facts));
    }

    private static (AgentCleanupRequests Store, Clock Clock, CleanupRequestFacts Facts) Fixture(
        CleanupAction action = CleanupAction.Recycle)
    {
        var clock = new Clock();
        var owner = new object();
        var scan = new object();
        var policy = new object();
        var scope = new object();
        var first = new CleanupRootBinding(scope, 0);
        var second = new CleanupRootBinding(scope, 1);
        var window = new CleanupWindow(clock.GetTimestamp(), TimeSpan.FromMinutes(30));
        var candidates = ImmutableDictionary<OpaqueId, CleanupSourceCandidate>.Empty
            .Add(First, new(First, scan, first, new object())).Add(Second, new(Second, scan, second, new object()));
        var grants = ImmutableDictionary<(CleanupRootBinding, CleanupAction), CleanupSourceGrant>.Empty
            .Add((first, action), new(owner, policy, first, action, window))
            .Add((second, action), new(owner, policy, second, action, window));
        return (new(clock), clock,
            new(owner, scan, scope, policy, new object(), Scan, true, true,
                window, window, window, candidates, grants));
    }
}

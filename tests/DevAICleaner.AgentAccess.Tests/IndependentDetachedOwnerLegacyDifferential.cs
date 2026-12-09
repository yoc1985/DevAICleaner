using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task IndependentDetachedOwnerKeepsV1ReviewAndInventory() => OnSta(async dispatcher =>
    {
        var fixture = NewBridgeScratch();
        var roots = new[] { "red", "blue" };
        var files = new[] { @"red\trace.tmp", @"blue\trace.tmp" };
        foreach (var root in roots)
            Directory.CreateDirectory(Path.Combine(fixture, root));
        WriteBridgeFile(Path.Combine(fixture, files[0]), 31);
        WriteBridgeFile(Path.Combine(fixture, files[1]), 67);
        var hashes = files.Select(p => BridgeHash(Path.Combine(fixture, p))).ToArray();
        var spy = new IndependentNativeScanner(new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(fixture, []))));
        using var rig = new Rig(dispatcher, spy);
        await rig.OpenAsync([.. roots.Select(p => new AgentRootSelection(Path.Combine(fixture, p), p, [CleanMode.General]))]);
        await rig.PairAsync();
        var listed = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        Assert.Equal(roots, listed.Roots.Select(r => r.Label));
        Assert.All(listed.Roots, root => Assert.True(ContractValidation.IsId(root.Id.Value)));
        var args = new StartScanArgs([.. listed.Roots.Select(r => r.Id).Reverse()], ScanMode.General);
        async Task<OpaqueId> Scan(AccessEvent expected)
        {
            var start = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(args)).Value);
            Assert.True(ContractValidation.IsId(start.ScanId.Value));
            await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
            Assert.Equal(expected, rig.Access.LastEvent);
            var result = Assert.IsType<ScanStatusResult>(
                (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(start.ScanId))).Value);
            Assert.Equal(start.ScanId, result.Scan.ScanId);
            Assert.Equal(expected == AccessEvent.ScanComplete ? ScanState.Complete : ScanState.Partial, result.Scan.State);
            return start.ScanId;
        }
        var scan = await Scan(AccessEvent.ScanComplete);
        var page = await PageAsync(rig, scan);
        Assert.Null(page.NextCursor);
        Assert.All(page.Candidates, row =>
        {
            Assert.True(ContractValidation.IsId(row.Id.Value));
            Assert.False(row.RecyclingAvailable);
        });
        Assert.Equal(new long[] { 67, 31 }, page.Candidates.Select(c => c.EstimatedBytes));
        var invalid = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(scan, [UnexpectedId]));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, invalid.Error);
        var lower = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        var draft = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(scan, [.. page.Candidates.Select(c => c.Id)]))).Value);
        var upper = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        Assert.InRange(draft.ExpiresAtUtc, lower, upper);
        Assert.True(ContractValidation.IsId(draft.ProposalId.Value));
        Assert.Equal(2, draft.SubmittedCount);
        Assert.Equal(2, draft.ReviewableCount);
        var notice = Assert.IsType<AgentProposalNotice>(rig.Access.Pending);
        Assert.Equal(new AgentProposalNotice(draft.ProposalId, 2), notice);
        Assert.Null(rig.Access.Review);
        Assert.True(await rig.Access.OpenReviewAsync(draft.ProposalId));
        var review = Assert.IsType<AgentReview>(rig.Access.Review);
        Assert.Equal(files.Reverse().Select(p => Path.Combine(fixture, p)), review.Items.Select(row => row.PrivatePath));
        Assert.Equal(draft.ProposalId, review.Id);
        var discarded = rig.Access.Discard(draft.ProposalId);
        Assert.True(discarded);
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        Assert.Equal(AccessEvent.ProposalDiscarded, rig.Access.LastProposalEvent);
        var afterDiscard = await PageAsync(rig, scan);
        Assert.Equal(page.Candidates.ToArray(), afterDiscard.Candidates.ToArray());
        Assert.Null(afterDiscard.NextCursor);
        var duplicate = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(scan, [page.Candidates[0].Id]));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, duplicate.Error);
        spy.Limit = new(1, 10, TimeSpan.FromSeconds(10));
        var partial = await Scan(AccessEvent.ScanPartial);
        Assert.False(Assert.Single((await PageAsync(rig, partial)).Candidates).RecyclingAvailable);
        var stale = await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(scan));
        Assert.Equal(ErrorCode.STALE_SCAN, stale.Error);
        Assert.Equal(hashes, files.Select(p => BridgeHash(Path.Combine(fixture, p))).ToArray());
    });
}

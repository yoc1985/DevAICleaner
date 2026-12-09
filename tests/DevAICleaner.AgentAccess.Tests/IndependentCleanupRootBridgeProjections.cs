using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task IndependentCleanupRootBridgeEstablishedProjections() => OnSta(async dispatcher =>
    {
        var fixture = NewBridgeScratch();
        string[] roots = [Path.Combine(fixture, "source-a"), Path.Combine(fixture, "source-b")];
        string[] paths = [Path.Combine(roots[0], "trace.tmp"), Path.Combine(roots[1], "trace.tmp")];
        Directory.CreateDirectory(roots[0]);
        Directory.CreateDirectory(roots[1]);
        WriteBridgeFile(paths[0], 31);
        WriteBridgeFile(paths[1], 47);
        var hashes = paths.Select(BridgeHash).ToArray();
        var scanner = new WindowsScanner(new ScanProtectionContext(fixture, []), new BridgeTime());
        var selected = roots.Select(path => new ScanScopeSelection(path, [CleanMode.General])).ToArray();
        var small = new ScanLimits(1, 10, TimeSpan.FromSeconds(10));
        var binding = await scanner.BindScopeAsync(selected);
        Assert.Equal(ScanScopeStatus.Success, binding.Status);
        using var scope = Assert.IsAssignableFrom<WindowsScanScope>(binding.Scope);
        var scoped = await scanner.ScanScopedAsync(scope, CleanMode.General, [1, 0]);
        var scopedPartial = await scanner.ScanScopedAsync(scope, CleanMode.General, [1, 0], limits: small);
        var scopedRefused = await scanner.ScanScopedAsync(scope, CleanMode.AiDev, [0]);
        Assert.Equal(ScanScopeStatus.Success, scoped.Status);
        Assert.Equal(ScanStatus.Complete, scoped.Scan!.Status);
        Assert.Equal(paths.Reverse(), scoped.Scan.Items.Select(item => item.FullPath));
        Assert.Equal(ScanScopeStatus.Success, scopedPartial.Status);
        Assert.Equal(ScanStatus.Partial, scopedPartial.Scan!.Status);
        Assert.Equal(paths[1], Assert.Single(scopedPartial.Scan.Items).FullPath);
        Assert.Equal(new ScopedScanResult(ScanScopeStatus.Refused, null), scopedRefused);

        var ordinary = await scanner.ScanAsync(new ScanRequest(CleanMode.General, roots.Reverse()));
        Assert.Equal(ScanStatus.Complete, ordinary.Status);
        Assert.Equal(paths.Reverse(), ordinary.Items.Select(item => item.FullPath));
        var prepared = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, roots.Reverse()));
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        var manual = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
        Assert.Equal(ScanStatus.Complete, manual.Status);
        Assert.Equal(paths.Reverse(), manual.Items.Select(item => item.FullPath));

        var spy = new IndependentNativeScanner(new AgentScopeScanner(scanner));
        using var rig = new Rig(dispatcher, spy);
        await rig.OpenAsync([.. roots.Select((p, i) => new AgentRootSelection(p, $"Sandbox {i}", [CleanMode.General]))]);
        await rig.PairAsync();
        var visible = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        Assert.Equal(2, visible.Roots.Length);
        var args = new StartScanArgs([.. visible.Roots.Select(r => r.Id).Reverse()], ScanMode.General);
        async Task<(ScanStatusResult Status, ListCandidatesResult Page, OpaqueId Id)> Inspect(AccessEvent expected)
        {
            var start = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(args)).Value);
            await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
            Assert.Equal(expected, rig.Access.LastEvent);
            var status = Assert.IsType<ScanStatusResult>(
                (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(start.ScanId))).Value);
            Assert.Equal(start.ScanId, status.Scan.ScanId);
            var page = await PageAsync(rig, start.ScanId);
            Assert.Null(page.NextCursor);
            Assert.All(page.Candidates, c => Assert.False(c.RecyclingAvailable));
            return (status, page, start.ScanId);
        }
        var complete = await Inspect(AccessEvent.ScanComplete);
        Assert.Equal(ScanState.Complete, complete.Status.Scan.State);
        Assert.Equal(new long[] { 31, 47 }, complete.Page.Candidates.Select(c => c.EstimatedBytes).Order().ToArray());
        var invalid = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(complete.Id, [UnexpectedId]));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, invalid.Error);
        Assert.Equal(hashes, paths.Select(BridgeHash).ToArray());
        var lower = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        var reply = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(complete.Id, [.. complete.Page.Candidates.Select(c => c.Id)]))).Value);
        var upper = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        Assert.InRange(reply.ExpiresAtUtc, lower, upper);
        Assert.Equal(2, reply.SubmittedCount);
        Assert.Equal(2, reply.ReviewableCount);
        Assert.Null(rig.Access.Review);
        var notice = Assert.IsType<AgentProposalNotice>(rig.Access.Pending);
        Assert.Equal(reply.ProposalId, notice.Id);
        Assert.True(await rig.Access.OpenReviewAsync(reply.ProposalId));
        var review = Assert.IsType<AgentReview>(rig.Access.Review);
        Assert.Equal(reply.ProposalId, review.Id);
        Assert.Equal(paths, review.Items.Select(row => row.PrivatePath).Order().ToArray());
        var discarded = rig.Access.Discard(reply.ProposalId);
        Assert.True(discarded);
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);

        spy.Limit = small;
        var partial = await Inspect(AccessEvent.ScanPartial);
        Assert.Equal(ScanState.Partial, partial.Status.Scan.State);
        Assert.Single(partial.Page.Candidates);
        var denied = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(partial.Id, [UnexpectedId]));
        Assert.Equal(ErrorCode.STALE_SCAN, denied.Error);
        Assert.Equal(hashes, paths.Select(BridgeHash).ToArray());
    });
}

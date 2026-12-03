using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task LocalChoicesAndOpaqueScopeAreTheOnlyInputsToTheScanner() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        Assert.False(await rig.Access.EnableAsync([Roots[0] with { Alias = @"Q:\private" }]));
        Assert.Equal(0, rig.Scanner.Binds);
        Assert.Equal(0, rig.Opens);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        Assert.Equal("Área de revisión", root.Label);
        Assert.True(ContractValidation.IsId(root.Id.Value));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<StartScanResult>(
            new StartScanArgs([UnexpectedId], ScanMode.Development))).Error);
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<StartScanResult>(
            new StartScanArgs([root.Id], ScanMode.General))).Error);
        Assert.Equal(0, rig.Scanner.Scans);
        var restrictions = ScanSettings.Parse("""
            { "schemaVersion": 1, "disabledRuleIds": [], "protectedPaths": ["Q:\\SyntheticProtected"] }
            """);
        rig.Restrictions = () => restrictions;
        var id = await StartAsync(rig, root);
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanComplete);
        Assert.Same(restrictions, rig.Scanner.LastRestrictions);
        Assert.Equal([0], rig.Scanner.LastIndices);
        Assert.Equal(Roots[0].Path, Assert.Single(rig.Scanner.LastSelections!).Path);
        Assert.Equal(ScanState.Complete, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Value!.Scan.State);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(UnexpectedId))).Error);
        var candidate = Assert.Single((await PageAsync(rig, id)).Candidates);
        Assert.False(candidate.RecyclingAvailable);
        var serialized = JsonSerializer.Serialize(candidate);
        Assert.DoesNotContain("Private-item", serialized);
        Assert.DoesNotContain("SyntheticShare", serialized);
    });

    [Fact]
    public Task UnknownAndCrossScanCursorsFailAndPagesAreBounded() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Scanner.Scan = _ => Task.FromResult(Scanner.Observations(205));
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        var id = await ScanToCompletionAsync(rig, root);
        var first = await PageAsync(rig, id);
        Assert.Equal(100, first.Candidates.Length);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(first.NextCursor, (await PageAsync(rig, id)).NextCursor);
        var second = await PageAsync(rig, id, first.NextCursor);
        Assert.Equal(100, second.Candidates.Length);
        var last = await PageAsync(rig, id, second.NextCursor);
        Assert.Equal(5, last.Candidates.Length);
        Assert.Null(last.NextCursor);
        Assert.Equal(205, first.Candidates.Concat(second.Candidates).Concat(last.Candidates).Select(c => c.Id).Distinct().Count());
        var next = await ScanToCompletionAsync(rig, root);
        Assert.NotEqual(id, next);
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<ListCandidatesResult>(
            new ListCandidatesArgs(next, first.NextCursor))).Error);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(id))).Error);
    });

    [Fact]
    public Task ScanSlotBusyAndCancelledDrainingReadAreNotRetried() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        var read = new TaskCompletionSource<AgentScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = true;
        CancellationToken scanToken = default;
        rig.Scanner.Scan = token =>
        {
            if (busy)
                return Task.FromResult(new AgentScan(ScanScopeStatus.Busy, ScanState.Failed, 0, 0, []));
            scanToken = token;
            token.Register(() => cancel.TrySetResult());
            return read.Task;
        };
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        var start = new StartScanArgs([root.Id], ScanMode.Development);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<StartScanResult>(start)).Error);
        Assert.Equal(1, rig.Scanner.Scans);
        busy = false;
        var id = await StartAsync(rig, root);
        Assert.Equal(new Scan(id, ScanState.Running, 0, 0, 0),
            (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Value!.Scan);
        rig.Scanner.LastProgress!.Report(new(123, 32, TimeSpan.FromSeconds(1)));
        Assert.Equal(new Scan(id, ScanState.Running, 123, 0, 0),
            (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Value!.Scan);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<StartScanResult>(start)).Error);
        Assert.Equal(2, rig.Scanner.Scans);
        Assert.True((await rig.CallAsync<CancelScanResult>(new CancelScanArgs(id))).Value!.CancellationRequested);
        await cancel.Task.WaitAsync(rig.Token);
        Assert.True(scanToken.IsCancellationRequested);
        Assert.False((await rig.CallAsync<CancelScanResult>(new CancelScanArgs(id))).Value!.CancellationRequested);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<StartScanResult>(start)).Error);
        Assert.Equal(2, rig.Scanner.Scans);
        read.SetResult(Scanner.Observations());
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanCancelled);
        busy = true; // Caller wait left, but the scanner's owned native slot still refuses admission.
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<StartScanResult>(start)).Error);
        Assert.Empty((await PageAsync(rig, id)).Candidates);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [UnexpectedId]))).Error);
    });

    [Fact]
    public Task MonotonicRollingLimitResetsAtBoundaryAndSixtyFirstCloses() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        for (var i = 0; i < (Limits.RequestsPerWindow / 2); i++)
            await RootAsync(rig);
        rig.Clock.Advance(Limits.RequestWindow);
        for (var i = 0; i < Limits.RequestsPerWindow; i++)
            await RootAsync(rig);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Error);
        await rig.AssertEofAsync();
        await rig.WaitForRetirementAsync();
        Assert.Equal(AccessEvent.RateLimited, rig.Access.LastEvent);
    });

    [Fact]
    public Task LimitsAndResultExpiryPreventPartialProposals() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Scanner.Scan = _ => Task.FromResult(Scanner.Observations(5001) with { Visited = 100_001 });
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await StartAsync(rig, await RootAsync(rig));
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanPartial);
        var limits = rig.Scanner.LastLimits!;
        Assert.Equal(Limits.ScanTime, limits.MaxElapsed);
        Assert.Equal(Limits.VisitedEntries, limits.MaxEntries);
        Assert.Equal(Limits.Candidates, limits.MaxCandidates);
        var status = (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Value!.Scan;
        Assert.Equal((ScanState.Partial, 100_000, 5_000), (status.State, status.Visited, status.Candidates));
        var testPage = await PageAsync(rig, id);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [testPage.Candidates[0].Id]))).Error);
        rig.Clock.Advance(Limits.ResultLifetime);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Error);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(id))).Error);
    });

    [Fact]
    public Task DeadlineDoesNotPublishLateCandidatesEvenWhenWaiterReturnsData() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        var read = new TaskCompletionSource<AgentScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scanner.Scan = _ => read.Task;
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await StartAsync(rig, await RootAsync(rig));
        rig.Clock.Advance(Limits.ScanTime);
        read.SetResult(Scanner.Observations());
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanPartial);
        Assert.Empty((await PageAsync(rig, id)).Candidates);
    });

    [Fact]
    public Task ReviewShowsExactlySubmittedPathsLocallyAndDiscardIsOneUse() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Scanner.Scan = _ => Task.FromResult(Scanner.Observations(4));
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var c = (await PageAsync(rig, id)).Candidates;
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [UnexpectedId]))).Error);
        var p = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c[2].Id, c[0].Id]))).Value);
        Assert.Equal(2, p.SubmittedCount);
        Assert.Equal(2, p.ReviewableCount);
        Assert.DoesNotContain("Private-item", JsonSerializer.Serialize(p));
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c[1].Id]))).Error);
        Assert.Null(rig.Access.Review);
        Assert.True(await rig.Access.OpenReviewAsync(p.ProposalId));
        Assert.Equal([@"Q:\SyntheticShare\Private-item-2.tmp", @"Q:\SyntheticShare\Private-item-0.tmp"],
            rig.Access.Review!.Items.Select(i => i.PrivatePath));
        rig.Access.CloseReview();
        Assert.Null(rig.Access.Review);
        Assert.NotNull(rig.Access.Pending);
        Assert.True(rig.Access.Discard(p.ProposalId));
        Assert.Equal(AccessEvent.ProposalDiscarded, rig.Access.LastProposalEvent);
        Assert.False(rig.Access.Discard(p.ProposalId));
        Assert.False(await rig.Access.OpenReviewAsync(p.ProposalId));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c[0].Id, c[2].Id]))).Error);
        Assert.Equal(1, rig.Scanner.Scans);
    });

    [Fact]
    public Task InspectionOnlyItemsCannotEnterAProposalAndExpiredDetailsAreRemoved() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        var generated = Scanner.Observations(2);
        rig.Scanner.Scan = _ => Task.FromResult(generated with
        {
            Items = [generated.Items[0] with { Reason = CandidateReason.InspectionOnly }, generated.Items[1]]
        });
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var c = (await PageAsync(rig, id)).Candidates;
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, (await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c[0].Id]))).Error);
        var p = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c[1].Id]))).Value);
        Assert.True(await rig.Access.OpenReviewAsync(p.ProposalId));
        rig.Clock.Advance(Limits.ProposalLifetime);
        Assert.False(rig.Access.Discard(p.ProposalId));
        Assert.Null(rig.Access.Review);
        Assert.Null(rig.Access.Pending);
        Assert.Equal(AccessEvent.ProposalExpired, rig.Access.LastProposalEvent);
        Assert.False(await rig.Access.OpenReviewAsync(p.ProposalId));
    });

    [Fact]
    public Task OversizeProposalIsRejectedBeforeItCanEnterLocalReview() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Scanner.Scan = _ => Task.FromResult(Scanner.Observations(201));
        await rig.OpenAsync();
        await rig.PairAsync();
        var scan = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var first = await PageAsync(rig, scan);
        var second = await PageAsync(rig, scan, first.NextCursor);
        var third = await PageAsync(rig, scan, second.NextCursor);
        var ids = first.Candidates.Concat(second.Candidates).Concat(third.Candidates).Select(c => c.Id.Value);
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            version = 1, kind = "request", body = new
            {
                sequence = 6, operation = "prepareCleanup", arguments = new { scanId = scan.Value, candidateIds = ids }
            }
        }));
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await rig.Client.WriteAsync(header, rig.Token);
        await rig.Client.WriteAsync(payload, rig.Token);
        await rig.AssertEofAsync();
        await rig.WaitForRetirementAsync();
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        Assert.Equal(AccessEvent.ProtocolStopped, rig.Access.LastEvent);
    });

    [Fact]
    public Task UnusedBindingExpiresAndReleasesEvenWithoutTheClient() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        Assert.True(await rig.Access.EnableAsync(Roots));
        rig.Clock.Advance(Limits.PairingTime);
        await rig.WaitForRetirementAsync();
        Assert.True(rig.Scanner.LastBinding!.Disposed);
        Assert.True(rig.Endpoint.Disposed);
    });

    private static async Task<Root> RootAsync(Rig rig) =>
        Assert.Single(Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value).Roots);

    private static async Task<OpaqueId> StartAsync(Rig rig, Root root) =>
        Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(
            new StartScanArgs([root.Id], ScanMode.Development))).Value).ScanId;

    private static async Task<OpaqueId> ScanToCompletionAsync(Rig rig, Root root)
    {
        var id = await StartAsync(rig, root);
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanComplete);
        return id;
    }

    private static async Task<ListCandidatesResult> PageAsync(Rig rig, OpaqueId scan, OpaqueId? cursor = null) =>
        Assert.IsType<ListCandidatesResult>((await rig.CallAsync<ListCandidatesResult>(
            new ListCandidatesArgs(scan, cursor))).Value);
}

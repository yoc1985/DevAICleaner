using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task CloseDuringBindingDisposesLateScopeAndNeverCreatesEndpoint() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        var binding = new Scanner.Binding();
        var late = new TaskCompletionSource<AgentBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scanner.Bind = _ => late.Task;
        var enable = rig.Access.EnableAsync(Roots);
        Assert.Equal(AccessPhase.Binding, rig.Access.Phase);
        rig.Access.Dispose();
        late.SetResult(new(ScanScopeStatus.Success, binding));
        Assert.False(await enable);
        Assert.True(binding.Disposed);
        Assert.Equal(0, rig.Opens);
        Assert.False(rig.Access.IsEnabled);
    });

    [Fact]
    public async Task BindingReturnedAfterDispatcherShutdownIsDisposed()
    {
        var binding = new Scanner.Binding();
        var late = new TaskCompletionSource<AgentBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(() =>
            {
                var scanner = new Scanner { Bind = _ => late.Task };
                var access = new AgentAccessService(dispatcher, scanner, () => ScanSettings.Default,
                    () => throw new InvalidOperationException("Never open a pipe after shutdown."), TimeProvider.System);
                var enable = access.EnableAsync(Roots);
                access.Dispose();
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                running.TrySetResult(enable);
            });
            try { Dispatcher.Run(); }
            finally { stopped.TrySetResult(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var deadline = TimeSpan.FromSeconds(3);
        var awaitingBinding = await running.Task.WaitAsync(deadline);
        await stopped.Task.WaitAsync(deadline);
        late.SetResult(new(ScanScopeStatus.Success, binding));
        Assert.False(await awaitingBinding.WaitAsync(deadline));
        Assert.True(binding.Disposed);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("disconnect")]
    [InlineData("close")]
    [InlineData("protections")]
    public Task RetirementDoesNotWaitForAnOwnedReadOrRestoreLateState(string why) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        var late = new TaskCompletionSource<AgentScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scanner.Scan = token =>
        {
            token.Register(() => cancelled.TrySetResult());
            return late.Task;
        };
        await rig.OpenAsync();
        await rig.PairAsync();
        await StartAsync(rig, await RootAsync(rig));
        switch (why)
        {
            case "revoke": rig.Access.Revoke(); break;
            case "disconnect": rig.Client.Dispose(); break;
            case "close": rig.Access.Dispose(); break;
            case "protections": rig.Access.InvalidateProtections(); break;
        }
        await rig.WaitForRetirementAsync();
        await cancelled.Task.WaitAsync(rig.Token);
        Assert.False(late.Task.IsCompleted);
        Assert.True(rig.Scanner.LastBinding!.Disposed);
        Assert.True(rig.Endpoint.Disposed);
        if (why != "disconnect")
            await rig.AssertEofAsync();
        late.SetResult(Scanner.Observations(2));
        Assert.Equal(AccessPhase.Off, rig.Access.Phase);
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        Assert.Equal(1, rig.Opens);
    });

    [Fact]
    public Task BusyValidationDoesNotLeakCacheAndChangedPolicyRetiresIt() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var c = Assert.Single((await PageAsync(rig, id)).Candidates);
        var p = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [c.Id]))).Value);
        Assert.True(await rig.Access.OpenReviewAsync(p.ProposalId));
        rig.Scanner.Validate = _ => Task.FromResult(ScanScopeStatus.Busy);
        Assert.Equal(ErrorCode.LIMIT_EXCEEDED, (await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(id))).Error);
        Assert.Null(rig.Access.Review);
        Assert.False(await rig.Access.OpenReviewAsync(p.ProposalId));
        Assert.Null(rig.Access.Review);
        rig.Scanner.Validate = _ => Task.FromResult(ScanScopeStatus.Stale);
        Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(id))).Error);
        await rig.WaitForRetirementAsync();
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        Assert.Equal(AccessEvent.ProposalStale, rig.Access.LastProposalEvent);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StaleQueuedReviewCannotRestorePrivateDetails(bool revoke) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var candidate = Assert.Single((await PageAsync(rig, id)).Candidates);
        var p = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(id, [candidate.Id]))).Value);
        var late = new TaskCompletionSource<ScanScopeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scanner.Validate = _ => late.Task;
        var review = rig.Access.OpenReviewAsync(p.ProposalId);
        if (revoke)
            rig.Access.Revoke();
        else
            rig.Access.CloseReview();
        late.SetResult(ScanScopeStatus.Success);
        Assert.False(await review);
        Assert.Null(rig.Access.Review);
        Assert.Equal(revoke ? AccessEvent.ProposalRevoked : AccessEvent.ProposalPending, rig.Access.LastProposalEvent);
    });

    [Fact]
    public Task RevocationWhileRequestValidationWaitsNeverPublishesCachedMetadata() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var id = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<ScanScopeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scanner.Validate = _ =>
        {
            begun.TrySetResult();
            return late.Task;
        };
        var request = new ListCandidatesArgs(id);
        await PipeWire.WriteRequestAsync(rig.Client, 3, request, rig.Token);
        await begun.Task.WaitAsync(rig.Token);
        rig.Access.Revoke();
        await rig.AssertEofAsync();
        late.SetResult(ScanScopeStatus.Success);
        Assert.Equal(AccessEvent.Revoked, rig.Access.LastEvent);
        Assert.Empty(rig.Access.ScopeLabels);
    });

    [Fact]
    public Task AuditIsBoundedToEventMetadataAndInMemory() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        for (var i = 0; i < 130; i++)
            Assert.False(await rig.Access.EnableAsync([]));
        var audit = rig.Access.AuditSnapshot();
        Assert.Equal(128, audit.Length);
        Assert.All(audit, e => Assert.Equal(AccessEvent.BindingRefused, e.Event));
        Assert.Equal(0, rig.Opens);
        rig.Access.Dispose();
        Assert.Empty(rig.Access.AuditSnapshot());
    });

    [Fact]
    public Task UnavailableSessionRestrictionsDoNotBindOrOpenAnything() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Restrictions = () => throw new InvalidOperationException();
        Assert.False(await rig.Access.EnableAsync(Roots));
        Assert.Equal(AccessEvent.BindingRefused, rig.Access.LastEvent);
        Assert.Equal(0, rig.Scanner.Binds);
        Assert.Equal(0, rig.Opens);
    });
}

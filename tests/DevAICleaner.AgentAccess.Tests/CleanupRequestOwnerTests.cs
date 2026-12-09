using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Theory]
    [InlineData(CleanupAction.Recycle)]
    [InlineData(CleanupAction.PermanentDelete)]
    public Task CleanupRequestOwnerTestsOnlyAnExplicitMatchingLocalGrantProducesAReceipt(CleanupAction action) =>
        OnSta(async dispatcher =>
        {
            var f = CreateOwnerFixture();
            using var rig = new Rig(dispatcher, f.Scanner);
            await rig.OpenAsync(f.Roots);
            await rig.PairAsync();
            var call = await ReadOwnerSubmissionAsync(rig, action);
            var before = f.Files.Select(BridgeHash).ToArray();
            var key = f.Scanner.Binding!;
            var wrongAction = action == CleanupAction.Recycle ? CleanupAction.PermanentDelete : CleanupAction.Recycle;

            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            Assert.True(rig.Access.SetDetachedSubmitGrants(key, [new(0, wrongAction, TimeSpan.FromMinutes(3))]));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            Assert.True(rig.Access.SetDetachedSubmitGrants(key, [new(1, action, TimeSpan.FromMinutes(3))]));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            using var foreign = new Scanner.Binding();
            Assert.False(rig.Access.SetDetachedSubmitGrants(foreign, [new(0, action, TimeSpan.FromMinutes(3))]));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));

            Assert.True(rig.Access.SetDetachedSubmitGrants(key, [new(0, action, TimeSpan.FromMinutes(3))]));
            var reply = Assert.IsType<CleanupReceipt>(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            Assert.True(ContractValidation.IsId(reply.RequestId.Value));
            Assert.NotEqual(call.ScanId, reply.RequestId);
            Assert.DoesNotContain(reply.RequestId, call.CandidateIds);
            Assert.Same(reply, rig.Access.ReadDetachedCleanupReceipt(reply.RequestId));
            Assert.Null(rig.Access.ReadDetachedCleanupReceipt(UnexpectedId));
            Assert.Null(rig.Access.Pending);
            Assert.Null(rig.Access.Review);
            Assert.Equal(AccessPhase.Connected, rig.Access.Phase);
            Assert.Equal(before, f.Files.Select(BridgeHash).ToArray());
            Assert.False(Assert.Single((await PageAsync(rig, call.ScanId)).Candidates).RecyclingAvailable);
        });

    [Fact]
    public Task CleanupRequestOwnerTestsEqualGrantReplacementCannotPublishOrClearASuccessor() => OnSta(async dispatcher =>
    {
        var f = CreateOwnerFixture();
        using var rig = new Rig(dispatcher, f.Scanner);
        await rig.OpenAsync(f.Roots);
        await rig.PairAsync();
        var call = await ReadOwnerSubmissionAsync(rig);
        var grant = new DetachedSubmitGrant(0, call.Action, TimeSpan.FromMinutes(3));
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [grant]));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<ScanScopeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Scanner.NextValidation = () => { started.SetResult(); return delayed.Task; };
        var old = rig.Access.SubmitDetachedCleanupAsync(call, rig.Token);
        await started.Task.WaitAsync(rig.Token);
        Assert.False(old.IsCompleted);

        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [grant]));
        var next = Assert.IsType<CleanupReceipt>(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        delayed.SetResult(ScanScopeStatus.Success);
        Assert.Null(await old.WaitAsync(rig.Token));
        Assert.Same(next, rig.Access.ReadDetachedCleanupReceipt(next.RequestId));
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, []));
        Assert.Null(rig.Access.ReadDetachedCleanupReceipt(next.RequestId));
    });

    [Theory]
    [InlineData("scan")]
    [InlineData("revoke")]
    [InlineData("settings")]
    [InlineData("cancel")]
    [InlineData("cancel-during-rejoin")]
    [InlineData("request-expiry")]
    [InlineData("native-expiry")]
    public Task CleanupRequestOwnerTestsRechecksOwnerFactsAfterValidation(string change) => OnSta(async dispatcher =>
    {
        var f = CreateOwnerFixture();
        using var rig = new Rig(dispatcher, f.Scanner);
        await rig.OpenAsync(f.Roots);
        await rig.PairAsync();
        var call = await ReadOwnerSubmissionAsync(rig);
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [new(0, call.Action, TimeSpan.FromMinutes(20))]));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<ScanScopeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Scanner.NextValidation = async () =>
        {
            Assert.Equal(ScanScopeStatus.Success,
                await f.Scanner.ValidateAsync(f.Scanner.Binding!, ScanSettings.Default, rig.Token));
            started.SetResult();
            return await delayed.Task;
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(rig.Token);
        var old = rig.Access.SubmitDetachedCleanupAsync(call, stop.Token);
        await started.Task.WaitAsync(rig.Token);
        Assert.False(old.IsCompleted);

        CleanupSubmission? successor = null;
        switch (change)
        {
            case "scan":
                successor = await ReadOwnerSubmissionAsync(rig);
                Assert.NotEqual(call.ScanId, successor.ScanId);
                break;
            case "revoke":
                rig.Access.Revoke();
                break;
            case "settings":
                rig.Restrictions = () => ScanSettings.Parse("""
                    {"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}
                    """);
                break;
            case "cancel":
                stop.Cancel();
                Assert.Null(await old.WaitAsync(rig.Token));
                successor = call;
                break;
            case "cancel-during-rejoin":
                f.Scanner.AfterNextKeyRead = stop.Cancel;
                successor = call;
                break;
            case "request-expiry":
                rig.Clock.Advance(TimeSpan.FromMinutes(10));
                successor = call;
                break;
            case "native-expiry":
                f.NativeClock.Advance(WindowsScanner.ScopeLifetime);
                break;
        }
        delayed.SetResult(ScanScopeStatus.Success);
        var oldReceipt = await old.WaitAsync(rig.Token);
        if (change == "cancel-during-rejoin")
        {
            Assert.True(stop.IsCancellationRequested);
            if (oldReceipt is not null)
                Assert.Null(rig.Access.ReadDetachedCleanupReceipt(oldReceipt.RequestId));
        }
        Assert.Null(oldReceipt);
        if (successor is not null)
            Assert.NotNull(await rig.Access.SubmitDetachedCleanupAsync(successor, rig.Token));
        else
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
    });

    [Fact]
    public Task CleanupRequestOwnerTestsEveryCandidateNeedsAnExactGrantedRoot() => OnSta(async dispatcher =>
    {
        var f = CreateOwnerFixture();
        using var rig = new Rig(dispatcher, f.Scanner);
        await rig.OpenAsync(f.Roots);
        await rig.PairAsync();
        var listed = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        var id = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(
            new StartScanArgs([.. listed.Roots.Select(r => r.Id).Reverse()], ScanMode.General))).Value).ScanId;
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanComplete);
        var page = await PageAsync(rig, id);
        Assert.Equal(2, page.Candidates.Length);
        var call = new CleanupSubmission(CleanupAction.Recycle, id, [.. page.Candidates.Select(c => c.Id)]);
        var left = new DetachedSubmitGrant(0, call.Action, TimeSpan.FromMinutes(1));
        var right = new DetachedSubmitGrant(1, call.Action, TimeSpan.FromMinutes(1));
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [left]));
        Assert.False(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [left, left]));
        Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [left, right]));
        Assert.NotNull(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        Assert.Null(rig.Access.Pending);
    });

    [Fact]
    public Task CleanupRequestOwnerTestsGrantDeadlineIsClosedAndReadsCannotRenewIt() => OnSta(async dispatcher =>
    {
        var f = CreateOwnerFixture();
        using var rig = new Rig(dispatcher, f.Scanner);
        await rig.OpenAsync(f.Roots);
        await rig.PairAsync();
        var call = await ReadOwnerSubmissionAsync(rig);
        var limit = TimeSpan.FromMinutes(1);
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [new(0, call.Action, limit)]));
        rig.Clock.Advance(limit - TimeSpan.FromTicks(1));
        var receipt = Assert.IsType<CleanupReceipt>(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
        rig.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
        Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
    });

    [Fact]
    public Task CleanupRequestOwnerTestsInspectionOnlyEvidenceDoesNotBecomeARequestCandidate() => OnSta(async dispatcher =>
    {
        var f = CreateOwnerFixture();
        using var rig = new Rig(dispatcher, f.Scanner);
        await rig.OpenAsync(f.Roots);
        await rig.PairAsync();
        f.Scanner.ProjectNextScan = scan =>
        {
            var original = Assert.IsType<AgentScanProvenance>(scan.Provenance);
            var inspection = Assert.Single(scan.Items) with { Reason = CandidateReason.InspectionOnly };
            return scan with
            {
                Items = [inspection],
                Provenance = original with { Rows = [Assert.Single(original.Rows) with { Row = inspection }] }
            };
        };
        var call = await ReadOwnerSubmissionAsync(rig, reason: CandidateReason.InspectionOnly);
        Assert.NotNull(rig.Access.ReadHistoricalCandidate(call.ScanId, Assert.Single(call.CandidateIds)));
        Assert.True(rig.Access.SetDetachedSubmitGrants(f.Scanner.Binding!, [new(0, call.Action, TimeSpan.FromMinutes(1))]));
        Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        var eligible = await ReadOwnerSubmissionAsync(rig);
        Assert.NotNull(await rig.Access.SubmitDetachedCleanupAsync(eligible, rig.Token));
    });

    private static async Task<CleanupSubmission> ReadOwnerSubmissionAsync(Rig rig,
        CleanupAction action = CleanupAction.PermanentDelete, CandidateReason reason = CandidateReason.StaleTemporaryFile)
    {
        var listed = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        var id = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(
            new StartScanArgs([listed.Roots[0].Id], ScanMode.General))).Value).ScanId;
        await rig.WaitAsync(() => rig.Access.LastEvent == AccessEvent.ScanComplete);
        var row = Assert.Single((await PageAsync(rig, id)).Candidates);
        Assert.Equal(reason, row.Reason);
        return new(action, id, [row.Id]);
    }

    private static (OwnerNativeScanner Scanner, AgentRootSelection[] Roots, string[] Files, Clock NativeClock) CreateOwnerFixture()
    {
        var temp = NewBridgeScratch();
        var one = Directory.CreateDirectory(Path.Combine(temp, "one")).FullName;
        var two = Directory.CreateDirectory(Path.Combine(temp, "two")).FullName;
        string[] paths = [Path.Combine(one, "source.tmp"), Path.Combine(two, "source.tmp")];
        WriteBridgeFile(paths[0], 11);
        WriteBridgeFile(paths[1], 29);
        var clock = new Clock();
        return (new(new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(temp, []), clock))),
            [new(one, "One", [CleanMode.General]), new(two, "Two", [CleanMode.General])], paths, clock);
    }

    private sealed class OwnerNativeScanner(IAgentScopeScanner native) : IAgentScopeScanner
    {
        public IDisposable? Binding;
        public Func<Task<ScanScopeStatus>>? NextValidation;
        public Action? AfterNextKeyRead;
        public Func<AgentScan, AgentScan>? ProjectNextScan;

        public async Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings,
            CancellationToken token)
        {
            var result = await native.BindAsync(roots, settings, token);
            Binding = result.Scope;
            return result;
        }

        public object? ReadBoundRootKey(IDisposable? binding, int rootIndex)
        {
            var key = native.ReadBoundRootKey(binding, rootIndex);
            Interlocked.Exchange(ref AfterNextKeyRead, null)?.Invoke();
            return key;
        }

        public Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token) =>
            Interlocked.Exchange(ref NextValidation, null)?.Invoke() ?? native.ValidateAsync(binding, settings, token);

        public async Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
            ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token)
        {
            var result = await native.ScanAsync(binding, mode, indices, settings, limits, progress, token);
            return Interlocked.Exchange(ref ProjectNextScan, null)?.Invoke(result) ?? result;
        }
    }
}

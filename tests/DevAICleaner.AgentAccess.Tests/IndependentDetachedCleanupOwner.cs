using System.Windows.Threading;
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
    public Task IndependentDetachedCleanupOwnerRequiresExactGrantEvenAfterV1Review(CleanupAction action) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var call = await ObserveDetached(rig, [1, 0], action);
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            var local = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
                new PrepareCleanupArgs(call.ScanId, [.. call.CandidateIds]))).Value);
            Assert.True(await rig.Access.OpenReviewAsync(local.ProposalId));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            Assert.True(rig.Access.Discard(local.ProposalId));

            var left = new DetachedSubmitGrant(0, action, TimeSpan.FromMinutes(40));
            var right = left with { RootSlot = 1 };
            var binding = scanner.Binding!;
            using var foreign = new Scanner.Binding();
            Assert.False(rig.Access.SetDetachedSubmitGrants(foreign, [left, right]));
            Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [left]));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            var otherAction = action == CleanupAction.Recycle ? CleanupAction.PermanentDelete : CleanupAction.Recycle;
            Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [left with { Action = otherAction }, right with { Action = otherAction }]));
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            var old = scanner.ReadBoundRootKey(binding, 0);
            Assert.NotNull(old);
            Assert.NotSame(old, scanner.ReadBoundRootKey(binding, 1));
            Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [left, right]));
            var startCount = scanner.Validations;
            foreach (var invalid in new[] {
                call with { Action = (CleanupAction)123 }, call with { ScanId = UnexpectedId },
                call with { CandidateIds = [] }, call with { CandidateIds = [call.CandidateIds[0], call.CandidateIds[0]] },
                call with { CandidateIds = [call.CandidateIds[0], UnexpectedId] },
                call with { CandidateIds = [.. Enumerable.Repeat(UnexpectedId, Limits.Candidates + 1)] }
            })
                Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(invalid, rig.Token));
            Assert.Equal(startCount, scanner.Validations);
            var receipt = await AcceptDetached(rig, call);
            Assert.Null(rig.Access.ReadDetachedCleanupReceipt(UnexpectedId));
            Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            Assert.Equal(startCount + 1, scanner.Validations);
            Assert.Same(old, scanner.ReadBoundRootKey(binding, 0));
        });

    [Theory]
    [InlineData("replace")]
    [InlineData("invalid-replace")]
    [InlineData("cancel")]
    [InlineData("cancel-while-rejoining")]
    [InlineData("request")]
    [InlineData("request-successor")]
    [InlineData("scan")]
    [InlineData("native")]
    [InlineData("settings")]
    [InlineData("settings-throw")]
    [InlineData("preference-unavailable")]
    [InlineData("supersede")]
    [InlineData("revoke")]
    public Task IndependentDetachedCleanupOwnerRejoinsOnlyCurrentProof(string change) =>
        WithDetachedOwner(async (_, rig, scanner, native, _) =>
        {
            var call = await ObserveDetached(rig, [0]);
            var evidence = rig.Access.ReadHistoricalCandidate(call.ScanId, call.CandidateIds[0]);
            Assert.NotNull(evidence);
            var grant = new DetachedSubmitGrant(0, call.Action, TimeSpan.FromMinutes(44));
            var binding = scanner.Binding!;
            Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [grant]));
            if (change == "scan")
                rig.Clock.Advance(Limits.ResultLifetime - TimeSpan.FromTicks(1));
            if (change == "native")
                native.Advance(WindowsScanner.ScopeLifetime - TimeSpan.FromTicks(1));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(rig.Token);
            var (old, release) = await HoldDetached(rig, scanner, call, stop.Token);
            CleanupSubmission? successor = null;
            CleanupReceipt? next = null;
            switch (change)
            {
                case "replace":
                    Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [grant]));
                    next = await AcceptDetached(rig, call);
                    break;
                case "invalid-replace":
                    Assert.False(rig.Access.SetDetachedSubmitGrants(binding, [grant, grant]));
                    break;
                case "cancel":
                    stop.Cancel();
                    Assert.Null(await old.WaitAsync(rig.Token));
                    successor = call;
                    break;
                case "cancel-while-rejoining":
                    scanner.AfterLookup = stop.Cancel;
                    successor = call;
                    break;
                case "request":
                    rig.Clock.Advance(TimeSpan.FromMinutes(10));
                    successor = call;
                    break;
                case "request-successor":
                    rig.Clock.Advance(TimeSpan.FromMinutes(10));
                    next = await AcceptDetached(rig, call);
                    break;
                case "scan":
                    rig.Clock.Advance(TimeSpan.FromTicks(1));
                    Assert.Null(rig.Access.ReadHistoricalCandidate(call.ScanId, call.CandidateIds[0]));
                    break;
                case "native":
                    native.Advance(TimeSpan.FromTicks(1));
                    Assert.Null(scanner.ReadBoundRootKey(binding, 0));
                    break;
                case "settings":
                    rig.Restrictions = () => ScanSettings.Parse(
                        """{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
                    break;
                case "settings-throw":
                    rig.Restrictions = () => throw new InvalidOperationException("synthetic preference read");
                    break;
                case "preference-unavailable":
                    rig.Access.SetPreferencesAvailable(false);
                    break;
                case "supersede":
                    successor = await ObserveDetached(rig, [0]);
                    Assert.NotEqual(call.ScanId, successor.ScanId);
                    Assert.Null(rig.Access.ReadHistoricalCandidate(call.ScanId, call.CandidateIds[0]));
                    next = await AcceptDetached(rig, successor);
                    break;
                case "revoke":
                    rig.Access.Revoke();
                    break;
            }
            release.SetResult(ScanScopeStatus.Success);
            var completed = await old.WaitAsync(rig.Token);
            if (change == "cancel-while-rejoining")
            {
                Assert.True(stop.IsCancellationRequested);
                var cached = completed is not null &&
                    ReferenceEquals(completed, rig.Access.ReadDetachedCleanupReceipt(completed.RequestId));
                Assert.True(completed is null, $"Canceled submit returned a receipt; same receipt is readable: {cached}.");
            }
            if (change == "invalid-replace")
            {
                Assert.NotNull(completed);
                Assert.Same(completed, rig.Access.ReadDetachedCleanupReceipt(completed.RequestId));
            }
            else
                Assert.Null(completed);
            if (next is not null)
                Assert.Same(next, rig.Access.ReadDetachedCleanupReceipt(next.RequestId));
            else if (successor is not null)
                await AcceptDetached(rig, successor);
            else if (change != "invalid-replace")
                Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            if (change is "replace" or "invalid-replace" or "request" or "request-successor" or "cancel")
                Assert.Same(evidence, rig.Access.ReadHistoricalCandidate(call.ScanId, call.CandidateIds[0]));
        });

    [Theory]
    [InlineData("terminal")]
    [InlineData("grant-deadline")]
    [InlineData("rescan")]
    [InlineData("revoke")]
    [InlineData("policy")]
    public Task IndependentDetachedCleanupOwnerExistingReceiptDoesNotSurvive(string why) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var call = await ObserveDetached(rig, [0]);
            var duration = TimeSpan.FromMinutes(2);
            var grant = new DetachedSubmitGrant(0, call.Action, duration);
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [grant]));
            var receipt = await AcceptDetached(rig, call);
            Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            switch (why)
            {
                case "terminal":
                    CloseBeforeOwnerRetires(rig);
                    Assert.False(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [grant]));
                    break;
                case "grant-deadline":
                    rig.Clock.Advance(duration - TimeSpan.FromTicks(1));
                    Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
                    rig.Clock.Advance(TimeSpan.FromTicks(1));
                    break;
                case "rescan":
                    await ObserveDetached(rig, [0]);
                    break;
                case "revoke":
                    rig.Access.Revoke();
                    break;
                case "policy":
                    rig.Restrictions = () => throw new InvalidOperationException("synthetic preference read");
                    Assert.Null(rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
                    rig.Restrictions = () => ScanSettings.Default;
                    break;
            }
            Assert.Null(rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            if (why == "terminal")
                await rig.WaitForRetirementAsync();
        });

    [Fact]
    public Task IndependentDetachedCleanupOwnerTerminalPrecedesQueuedPublication() =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var call = await ObserveDetached(rig, [0]);
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [new(0, call.Action, TimeSpan.FromMinutes(3))]));
            var (old, release) = await HoldDetached(rig, scanner, call, rig.Token);
            CloseBeforeOwnerRetires(rig);
            release.SetResult(ScanScopeStatus.Success);
            Assert.Null(await old.WaitAsync(rig.Token));
            await rig.WaitForRetirementAsync();
            Assert.Null(rig.Access.ReadHistoricalCandidate(call.ScanId, call.CandidateIds[0]));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IndependentDetachedCleanupOwnerProjectionIsNotProvenance(bool sameValueCopy) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            scanner.Map = scan =>
            {
                var row = Assert.Single(scan.Items);
                if (sameValueCopy)
                    return scan with { Items = [row with { }] };
                var inspection = row with { Reason = CandidateReason.InspectionOnly };
                return scan with
                {
                    Items = [inspection],
                    Provenance = scan.Provenance! with
                    {
                        Rows = [Assert.Single(scan.Provenance.Rows) with { Row = inspection }]
                    }
                };
            };
            var bad = await ObserveDetached(rig, [0]);
            Assert.Equal(!sameValueCopy, rig.Access.ReadHistoricalCandidate(bad.ScanId, bad.CandidateIds[0]) is not null);
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [new(0, bad.Action, TimeSpan.FromMinutes(3))]));
            var calls = scanner.Validations;
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(bad, rig.Token));
            Assert.Equal(calls, scanner.Validations);
            await AcceptDetached(rig, await ObserveDetached(rig, [0]));
        });

    [Theory]
    [InlineData(CleanupAction.Recycle)]
    [InlineData(CleanupAction.PermanentDelete)]
    public Task IndependentDetachedCleanupRejectionSettlesExactOrder(CleanupAction action) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var page = await ObserveDetached(rig, [0, 1], action);
            var call = page with { CandidateIds = [page.CandidateIds[1], page.CandidateIds[0]] };
            var lifetime = TimeSpan.FromMinutes(40);
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [new(0, action, lifetime), new(1, action, lifetime)]));
            var receipt = await AcceptDetached(rig, call);
            var validations = scanner.Validations;
            var decision = CaptureDetachedRejection(rig, call);
            Assert.Null(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));

            Assert.True(rig.Access.RejectDetachedCleanup(decision, rig.Token));

            var result = Assert.IsType<DetachedCleanupRejection>(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.Equal(receipt.RequestId, result.RequestId);
            Assert.Equal(action, result.Action);
            Assert.Equal(call.CandidateIds.ToArray(), result.Rows.Select(row => row.CandidateId).ToArray());
            Assert.All(result.Rows, row =>
            {
                Assert.Equal(DetachedRejectionState.NotProcessed, row.State);
                Assert.Equal(DetachedRejectionReason.OwnerRejected, row.Reason);
            });
            Assert.Null(rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            Assert.Null(rig.Access.PrepareDetachedRejection());
            Assert.Null(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
            Assert.False(rig.Access.RejectDetachedCleanup(decision, rig.Token));
            Assert.Null(rig.Access.ReadDetachedCleanupRejection(UnexpectedId));
            Assert.Same(result, rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.Equal(validations, scanner.Validations);
        });

    [Theory]
    [InlineData("method")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("substitution")]
    [InlineData("short")]
    [InlineData("reordered")]
    [InlineData("receipt-as-identity")]
    public Task IndependentDetachedCleanupRejectionRefusesInexactDecision(string change) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var page = await ObserveDetached(rig, [0, 1, 2]);
            var (a, b, x) = (page.CandidateIds[0], page.CandidateIds[1], page.CandidateIds[2]);
            var call = page with { CandidateIds = [a, b] };
            var grant = new DetachedSubmitGrant(0, call.Action, TimeSpan.FromMinutes(40));
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!,
                [grant, grant with { RootSlot = 1 }, grant with { RootSlot = 2 }]));
            var receipt = await AcceptDetached(rig, call);
            var validations = scanner.Validations;
            var decision = CaptureDetachedRejection(rig, call);
            var inexact = change switch
            {
                "method" => decision with { Action = CleanupAction.Recycle },
                "missing" => decision with { CandidateIds = default },
                "duplicate" => decision with { CandidateIds = [a, a] },
                "substitution" => decision with { CandidateIds = [a, x] },
                "short" => decision with { CandidateIds = [a] },
                "reordered" => decision with { CandidateIds = [b, a] },
                "receipt-as-identity" => decision with { Identity = receipt.RequestId },
                _ => throw new InvalidOperationException(change)
            };
            Assert.False(rig.Access.RejectDetachedCleanup(inexact, rig.Token));
            Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            Assert.Null(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.True(rig.Access.RejectDetachedCleanup(decision, rig.Token));
            Assert.NotNull(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.Equal(validations, scanner.Validations);
        }, includeThirdRoot: true);

    [Theory]
    [InlineData("replace", false)]
    [InlineData("rescan", false)]
    [InlineData("request-deadline", false)]
    [InlineData("grant-deadline", false)]
    [InlineData("policy", false)]
    [InlineData("revoke", false)]
    [InlineData("disconnect", false)]
    [InlineData("replace", true)]
    [InlineData("rescan", true)]
    [InlineData("request-deadline", true)]
    [InlineData("grant-deadline", true)]
    [InlineData("policy", true)]
    [InlineData("revoke", true)]
    [InlineData("disconnect", true)]
    public Task IndependentDetachedCleanupRejectionDoesNotSurviveInvalidation(string change, bool settled) =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var call = await ObserveDetached(rig, [0]);
            var duration = change == "grant-deadline" ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(40);
            var grant = new DetachedSubmitGrant(0, call.Action, duration);
            var binding = scanner.Binding!;
            Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [grant]));
            var receipt = await AcceptDetached(rig, call);
            var decision = CaptureDetachedRejection(rig, call);
            if (settled)
            {
                Assert.True(rig.Access.RejectDetachedCleanup(decision, rig.Token));
                Assert.NotNull(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            }

            CleanupSubmission? successor = null;
            switch (change)
            {
                case "replace":
                    Assert.True(rig.Access.SetDetachedSubmitGrants(binding, [grant]));
                    successor = call;
                    break;
                case "rescan":
                    successor = await ObserveDetached(rig, [0]);
                    Assert.NotEqual(call.ScanId, successor.ScanId);
                    break;
                case "grant-deadline":
                case "request-deadline":
                    var deadline = change == "grant-deadline" ? duration : TimeSpan.FromMinutes(10);
                    rig.Clock.Advance(deadline - TimeSpan.FromTicks(1));
                    if (settled)
                        Assert.NotNull(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
                    else
                        CaptureDetachedRejection(rig, call);
                    rig.Clock.Advance(TimeSpan.FromTicks(1));
                    if (change == "request-deadline")
                        successor = call;
                    break;
                case "policy":
                    rig.Restrictions = () => ScanSettings.Parse(
                        """{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
                    break;
                case "revoke":
                    rig.Access.Revoke();
                    break;
                case "disconnect":
                    CloseBeforeOwnerRetires(rig);
                    break;
            }

            if (settled)
                Assert.Null(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            else if (change == "request-deadline")
                Assert.False(rig.Access.RejectDetachedCleanup(decision, rig.Token));

            // Exercise the stale decision again with a successor in the slot where possible.
            var nextReceipt = successor is not null ? await AcceptDetached(rig, successor) : null;
            var validations = scanner.Validations;
            Assert.False(rig.Access.RejectDetachedCleanup(decision, rig.Token));
            Assert.Null(rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            Assert.Null(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            if (successor is not null && nextReceipt is not null)
            {
                Assert.NotEqual(receipt.RequestId, nextReceipt.RequestId);
                Assert.Same(nextReceipt, rig.Access.ReadDetachedCleanupReceipt(nextReceipt.RequestId));
                Assert.Null(rig.Access.ReadDetachedCleanupRejection(nextReceipt.RequestId));
                Assert.True(rig.Access.RejectDetachedCleanup(CaptureDetachedRejection(rig, successor), rig.Token));
                var result = Assert.IsType<DetachedCleanupRejection>(rig.Access.ReadDetachedCleanupRejection(nextReceipt.RequestId));
                Assert.False(rig.Access.RejectDetachedCleanup(decision, rig.Token));
                Assert.Same(result, rig.Access.ReadDetachedCleanupRejection(nextReceipt.RequestId));
            }
            Assert.Equal(validations, scanner.Validations);
            if (change == "disconnect")
                await rig.WaitForRetirementAsync();
        });

    [Fact]
    public Task IndependentDetachedCleanupRejectionCancellationDuringFactsLeavesPending() =>
        WithDetachedOwner(async (_, rig, scanner, _, _) =>
        {
            var call = await ObserveDetached(rig, [0]);
            Assert.True(rig.Access.SetDetachedSubmitGrants(scanner.Binding!, [new(0, call.Action, TimeSpan.FromMinutes(40))]));
            var receipt = await AcceptDetached(rig, call);
            var decision = CaptureDetachedRejection(rig, call);
            var validations = scanner.Validations;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(rig.Token);
            scanner.AfterLookup = stop.Cancel;
            Assert.False(rig.Access.RejectDetachedCleanup(decision, stop.Token));
            Assert.True(stop.IsCancellationRequested);
            Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
            Assert.Null(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.True(rig.Access.RejectDetachedCleanup(decision, rig.Token));
            Assert.NotNull(rig.Access.ReadDetachedCleanupRejection(receipt.RequestId));
            Assert.Equal(validations, scanner.Validations);
        });

    private static DetachedCleanupRejectionDecision CaptureDetachedRejection(Rig rig, CleanupSubmission call)
    {
        var decision = Assert.IsType<DetachedCleanupRejectionDecision>(rig.Access.PrepareDetachedRejection());
        Assert.Equal(call.Action, decision.Action);
        Assert.Equal(call.CandidateIds.ToArray(), decision.CandidateIds.ToArray());
        return decision;
    }

    private static void CloseBeforeOwnerRetires(Rig rig)
    {
        rig.Client.Dispose();
        Assert.True(SpinWait.SpinUntil(() => rig.Endpoint.Identity.Disposed, TimeSpan.FromSeconds(3)));
        Assert.False(rig.Access.IsEnabled);
        Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
        Assert.False(rig.Endpoint.Disposed);
    }

    private static async Task<(Task<CleanupReceipt?> Old, TaskCompletionSource<ScanScopeStatus> Release)>
        HoldDetached(Rig rig, DetachedVerifierScanner scanner, CleanupSubmission call, CancellationToken stop)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ScanScopeStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.ValidateNext = () => { entered.SetResult(); return release.Task; };
        var old = rig.Access.SubmitDetachedCleanupAsync(call, stop);
        var first = await Task.WhenAny(entered.Task, old).WaitAsync(rig.Token);
        Assert.True(ReferenceEquals(entered.Task, first),
            old.IsCompletedSuccessfully ? $"Submit returned early: {old.Result}" : $"Submit state: {old.Status}");
        Assert.False(old.IsCompleted);
        return (old, release);
    }

    private static async Task<CleanupReceipt> AcceptDetached(Rig rig, CleanupSubmission call)
    {
        var receipt = Assert.IsType<CleanupReceipt>(await rig.Access.SubmitDetachedCleanupAsync(call, rig.Token));
        Assert.True(ContractValidation.IsId(receipt.RequestId.Value));
        Assert.NotEqual(call.ScanId, receipt.RequestId);
        Assert.DoesNotContain(receipt.RequestId, call.CandidateIds);
        Assert.Same(receipt, rig.Access.ReadDetachedCleanupReceipt(receipt.RequestId));
        return receipt;
    }

    private static async Task<CleanupSubmission> ObserveDetached(Rig rig, int[] slots,
        CleanupAction action = CleanupAction.PermanentDelete)
    {
        var roots = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        var reply = await rig.CallAsync<StartScanResult>(new StartScanArgs([.. slots.Select(i => roots.Roots[i].Id)], ScanMode.General));
        var id = Assert.IsType<StartScanResult>(reply.Value).ScanId;
        await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
        Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
        var page = await PageAsync(rig, id);
        Assert.Equal(slots.Length, page.Candidates.Length);
        Assert.All(page.Candidates, row => Assert.False(row.RecyclingAvailable));
        return new(action, id, [.. page.Candidates.Select(c => c.Id)]);
    }

    private static Task WithDetachedOwner(
        Func<Dispatcher, Rig, DetachedVerifierScanner, Clock, string[], Task> body,
        bool includeThirdRoot = false) => OnSta(async dispatcher =>
    {
        var folder = NewBridgeScratch();
        string[] names = includeThirdRoot ? ["alpha", "beta", "gamma"] : ["alpha", "beta"];
        string[] roots = [.. names.Select(dir => Directory.CreateDirectory(Path.Combine(folder, dir)).FullName)];
        string[] files = [.. roots.Select(root => Path.Combine(root, "match.tmp"))];
        WriteBridgeFile(files[0], 13);
        WriteBridgeFile(files[1], 57);
        if (includeThirdRoot)
            WriteBridgeFile(files[2], 83);
        var before = files.Select(BridgeHash).ToArray();
        var native = new Clock();
        var spy = new DetachedVerifierScanner(new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(folder, []), native)));
        using var rig = new Rig(dispatcher, spy);
        await rig.OpenAsync([.. roots.Select((p, i) => new AgentRootSelection(p, $"Sandbox {i}", [CleanMode.General]))]);
        await rig.PairAsync();
        try { await body(dispatcher, rig, spy, native, files); }
        finally
        {
            Assert.Equal(before, files.Select(BridgeHash).ToArray());
            Assert.Null(rig.Access.Pending);
            Assert.Null(rig.Access.Review);
        }
    });

    private sealed class DetachedVerifierScanner(IAgentScopeScanner inner) : IAgentScopeScanner
    {
        public IDisposable? Binding;
        public Action? AfterLookup;
        public Func<Task<ScanScopeStatus>>? ValidateNext;
        public Func<AgentScan, AgentScan>? Map;
        public int Validations;

        public async Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings, CancellationToken token)
        {
            var bind = await inner.BindAsync(roots, settings, token);
            Binding = bind.Scope;
            return bind;
        }

        public object? ReadBoundRootKey(IDisposable? binding, int index)
        {
            var key = inner.ReadBoundRootKey(binding, index);
            Interlocked.Exchange(ref AfterLookup, null)?.Invoke();
            return key;
        }

        public async Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token)
        {
            Interlocked.Increment(ref Validations);
            var next = Interlocked.Exchange(ref ValidateNext, null);
            var status = await inner.ValidateAsync(binding, settings, token).ConfigureAwait(false);
            return next is not null && status == ScanScopeStatus.Success ? await next().ConfigureAwait(false) : status;
        }

        public async Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
            ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token)
        {
            var scan = await inner.ScanAsync(binding, mode, indices, settings, limits, progress, token);
            return Interlocked.Exchange(ref Map, null)?.Invoke(scan) ?? scan;
        }
    }
}

using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    partial void CheckIndependentNativeHistory(Rig rig, IndependentNativeScanner spy, OpaqueId scan,
        ListCandidatesResult page, string[] files, ref bool historicalReadObserved)
    {
        var data = Assert.IsType<AgentScan>(spy.Last);
        var proof = Assert.IsType<AgentScanProvenance>(data.Provenance);
        Assert.Same(spy.Bound, proof.Binding);
        Assert.Equal(2, proof.Rows.Length);
        Assert.NotSame(proof.Rows[0].RootKey, proof.Rows[1].RootKey);
        foreach (var candidate in page.Candidates)
        {
            var index = candidate.EstimatedBytes == 11 ? 0 : 1;
            var exact = Assert.Single(proof.Rows.Where(row => row.Original.FullPath == files[index]));
            Assert.Same(data.Items.Single(i => i.PrivatePath == files[index]), exact.Row);
            Assert.Same(exact, rig.Access.ReadHistoricalCandidate(scan, candidate.Id));
            Assert.False(exact.Original.RecyclingAvailable);
        }
        Assert.Null(rig.Access.ReadHistoricalCandidate(UnexpectedId, page.Candidates[0].Id));
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        historicalReadObserved = true;
    }

    partial void CheckIndependentPartialHistory(Rig rig, IndependentNativeScanner spy, OpaqueId scan,
        ListCandidatesResult page)
    {
        Assert.Null(Assert.IsType<AgentScan>(spy.Last).Provenance);
        Assert.Null(rig.Access.ReadHistoricalCandidate(scan, Assert.Single(page.Candidates).Id));
    }

    [Fact]
    public Task IndependentDesktopProvenanceHistoricalNotCurrentIdentity() => OnSta(async dispatcher =>
    {
        var scratch = Path.Combine(Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")!,
            Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(Path.Combine(scratch, "granted")).FullName;
        var path = Path.Combine(root, "unchanged-name.tmp");
        var retired = Path.Combine(scratch, "kept-original.tmp");
        byte[] initial = [1, 2, 3];
        byte[] successor = [4, 5, 6, 7];
        File.WriteAllBytes(path, initial);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        var spy = new IndependentNativeScanner(new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(root, []))));
        using var rig = new Rig(dispatcher, spy);
        await rig.OpenAsync([new(root, "Historical only", [CleanMode.General])]);
        await rig.PairAsync();
        var selected = await RootAsync(rig);

        async Task<(OpaqueId Scan, OpaqueId Item)> Snapshot()
        {
            var scan = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(
                new StartScanArgs([selected.Id], ScanMode.General))).Value).ScanId;
            await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
            Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
            return (scan, Assert.Single((await PageAsync(rig, scan)).Candidates).Id);
        }

        var first = await Snapshot();
        var historical = Assert.IsType<AgentCandidateProvenance>(rig.Access.ReadHistoricalCandidate(first.Scan, first.Item));
        Assert.Equal(initial.Length, historical.Original.EstimatedBytes);
        File.Move(path, retired); // Preserve the original synthetic object outside the selected root.
        File.WriteAllBytes(path, successor);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-4));
        var validations = spy.Validations;
        Assert.Same(historical, rig.Access.ReadHistoricalCandidate(first.Scan, first.Item));
        Assert.Equal(validations, spy.Validations);
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        var second = await Snapshot();
        var next = Assert.IsType<AgentCandidateProvenance>(rig.Access.ReadHistoricalCandidate(second.Scan, second.Item));
        Assert.Equal(path, historical.Original.FullPath);
        Assert.Equal(path, next.Original.FullPath);
        Assert.NotEqual(historical.Original.Identity, next.Original.Identity);
        Assert.Equal(successor.Length, next.Original.EstimatedBytes);
        Assert.Same(historical.RootKey, next.RootKey);
        Assert.Null(rig.Access.ReadHistoricalCandidate(first.Scan, first.Item));
        rig.Access.Revoke();
        Assert.Null(rig.Access.ReadHistoricalCandidate(second.Scan, second.Item));
        Assert.Equal(initial, File.ReadAllBytes(retired));
        Assert.Equal(successor, File.ReadAllBytes(path));
    });

    [Theory]
    [InlineData("permutation")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("short")]
    [InlineData("mixed")]
    [InlineData("same-value")]
    [InlineData("duplicate-row")]
    [InlineData("duplicate-observation")]
    [InlineData("wrong-binding")]
    [InlineData("null-root")]
    public Task IndependentDesktopProvenanceExactJoins(string variant) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        var (native, scope) = await IndependentDesktopFixtureAsync();
        using (scope)
        {
            var p = Assert.IsType<AgentScanProvenance>(native.Provenance);
            var equal = p.Rows[1].Row with { };
            Assert.Equal(p.Rows[1].Row, equal);
            Assert.NotSame(p.Rows[1].Row, equal);
            var foreign = new AgentItem(p.Rows[1].Row.PrivatePath + ".unselected", p.Rows[1].Row.Risk,
                p.Rows[1].Row.Rule, p.Rows[1].Row.Reason, p.Rows[1].Row.EstimatedBytes);
            var bound = p with { Binding = rig.Scanner.LastBinding! };
            var shaped = variant switch
            {
                "permutation" => native with { Provenance = bound with { Rows = [p.Rows[1], p.Rows[0]] } },
                "null" => native with { Provenance = null },
                "empty" => native with { Provenance = bound with { Rows = [] } },
                "short" => native with { Provenance = bound with { Rows = [p.Rows[0]] } },
                "mixed" => native with { Provenance = bound with { Rows = [p.Rows[0], p.Rows[1] with { Row = foreign }] } },
                "same-value" => native with { Items = [native.Items[0], equal], Provenance = bound },
                "duplicate-row" => native with { Provenance = bound with { Rows = [p.Rows[0], p.Rows[0]] } },
                "duplicate-observation" => native with { Provenance = bound with
                    { Rows = [p.Rows[0], p.Rows[1] with { Original = p.Rows[0].Original }] } },
                "wrong-binding" => native with { Provenance = p },
                "null-root" => native with { Provenance = bound with { Rows = [p.Rows[0], p.Rows[1] with { RootKey = null! }] } },
                _ => throw new ArgumentOutOfRangeException(nameof(variant))
            };
            rig.Scanner.Scan = _ => Task.FromResult(shaped);
            var id = await ScanToCompletionAsync(rig, root);
            var page = await PageAsync(rig, id);
            Assert.Equal(2, page.Candidates.Length);
            foreach (var row in page.Candidates)
            {
                Assert.False(row.RecyclingAvailable);
                var actual = rig.Access.ReadHistoricalCandidate(id, row.Id);
                if (variant == "permutation")
                    Assert.Same(Assert.Single(p.Rows.Where(x => x.Row.EstimatedBytes == row.EstimatedBytes)), actual);
                else
                    Assert.Null(actual);
            }
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IndependentDesktopProvenanceReplacementAndExpiry(bool scopeExpiresFirst) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        var (native, scope) = await IndependentDesktopFixtureAsync();
        using (scope)
        {
            var data = native with { Provenance = native.Provenance! with { Binding = rig.Scanner.LastBinding! } };
            rig.Scanner.Scan = _ => Task.FromResult(data);
            var first = await ScanToCompletionAsync(rig, root);
            var old = (await PageAsync(rig, first)).Candidates[0].Id;
            Assert.NotNull(rig.Access.ReadHistoricalCandidate(first, old));

            if (scopeExpiresFirst)
                rig.Clock.Advance(WindowsScanner.ScopeLifetime - Limits.ResultLifetime + TimeSpan.FromMinutes(1));
            var replacement = new TaskCompletionSource<AgentScan>(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Scanner.Scan = _ => replacement.Task;
            var next = await StartAsync(rig, root);
            Assert.Null(rig.Access.ReadHistoricalCandidate(first, old));
            Assert.Equal(ScanState.Running, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(next))).Value!.Scan.State);
            replacement.SetResult(data);
            await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
            Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
            var current = (await PageAsync(rig, next)).Candidates[0].Id;
            Assert.NotEqual(old, current);
            Assert.Null(rig.Access.ReadHistoricalCandidate(next, old));
            Assert.Null(rig.Access.ReadHistoricalCandidate(first, current));
            Assert.NotNull(rig.Access.ReadHistoricalCandidate(next, current));
            var remaining = scopeExpiresFirst ? rig.Access.Remaining : Limits.ResultLifetime;
            rig.Clock.Advance(remaining - TimeSpan.FromTicks(1));
            Assert.NotNull(rig.Access.ReadHistoricalCandidate(next, current));
            rig.Clock.Advance(TimeSpan.FromTicks(1));
            Assert.Null(rig.Access.ReadHistoricalCandidate(next, current));
            if (scopeExpiresFirst)
            {
                await rig.WaitForRetirementAsync();
                Assert.True(rig.Scanner.LastBinding!.Disposed);
                Assert.Equal(AccessEvent.Expired, rig.Access.LastEvent);
            }
            else
            {
                Assert.True(rig.Access.IsEnabled);
                Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(next))).Error);
            }
        }
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("deadline")]
    [InlineData("publication-expiry")]
    [InlineData("revoke")]
    public Task IndependentDesktopProvenanceLatePublication(string variant) => OnSta(async dispatcher =>
    {
        var gateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkPublication = false;
        using var rig = new Rig(dispatcher, checkPreferences: _ =>
        {
            if (!checkPublication)
                return Task.FromResult(true);
            gateReached.TrySetResult();
            return release.Task;
        });
        rig.Access.SetPreferencesAvailable(true);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        var (native, scope) = await IndependentDesktopFixtureAsync();
        using (scope)
        {
            var owned = native with { Provenance = native.Provenance! with { Binding = rig.Scanner.LastBinding! } };
            rig.Scanner.Scan = _ => Task.FromResult(owned);
            var control = await ScanToCompletionAsync(rig, root);
            var old = (await PageAsync(rig, control)).Candidates[0].Id;
            Assert.NotNull(rig.Access.ReadHistoricalCandidate(control, old));
            var late = new TaskCompletionSource<AgentScan>(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Scanner.Scan = _ => late.Task;
            var id = await StartAsync(rig, root);
            Assert.Equal(ScanState.Running, (await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(id))).Value!.Scan.State);
            if (variant == "cancel")
                Assert.True((await rig.CallAsync<CancelScanResult>(new CancelScanArgs(id))).Value!.CancellationRequested);
            if (variant == "deadline")
                rig.Clock.Advance(Limits.ScanTime);
            checkPublication = true;
            late.SetResult(owned);
            var publicCompletion = rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
            Assert.Same(gateReached.Task, await Task.WhenAny(gateReached.Task, publicCompletion).WaitAsync(rig.Token));
            Assert.Null(rig.Access.ReadHistoricalCandidate(control, old));
            if (variant == "publication-expiry")
                rig.Clock.Advance(Limits.ResultLifetime);
            if (variant == "revoke")
                rig.Access.Revoke();
            checkPublication = false;
            release.SetResult(true);
            await publicCompletion;
            if (variant == "revoke")
            {
                await rig.WaitForRetirementAsync();
                await rig.AssertEofAsync();
                Assert.True(rig.Scanner.LastBinding!.Disposed);
                Assert.Equal(AccessEvent.Revoked, rig.Access.LastEvent);
            }
            else if (variant == "publication-expiry")
            {
                Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
                Assert.Equal(ErrorCode.STALE_SCAN, (await rig.CallAsync<ListCandidatesResult>(new ListCandidatesArgs(id))).Error);
            }
            else
            {
                Assert.Equal(variant == "cancel" ? AccessEvent.ScanCancelled : AccessEvent.ScanPartial, rig.Access.LastEvent);
                Assert.Empty((await PageAsync(rig, id)).Candidates);
            }
            Assert.Null(rig.Access.ReadHistoricalCandidate(id, old));
            Assert.Null(rig.Access.Pending);
            Assert.Null(rig.Access.Review);
        }
    });

    private static async Task<(AgentScan, IDisposable)> IndependentDesktopFixtureAsync()
    {
        var dir = Path.Combine(Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")!, Guid.NewGuid().ToString("N"));
        var temp = Directory.CreateDirectory(dir).FullName;
        for (var i = 1; i < 3; i++)
        {
            var file = Path.Combine(temp, $"object-{i}.tmp");
            File.WriteAllBytes(file, new byte[i * 19]);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        }
        var adapter = new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(temp, [])));
        var binding = await adapter.BindAsync([new(temp, [CleanMode.General])], ScanSettings.Default, default);
        Assert.Equal(ScanScopeStatus.Success, binding.Status);
        var scope = Assert.IsAssignableFrom<IDisposable>(binding.Scope);
        try
        {
            return (await adapter.ScanAsync(scope, CleanMode.General, [0], ScanSettings.Default, ScanLimits.Default,
                new Progress<ScanProgress>(), default), scope);
        }
        catch { scope.Dispose(); throw; }
    }
}

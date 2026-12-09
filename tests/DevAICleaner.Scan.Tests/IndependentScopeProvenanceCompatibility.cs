using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class IndependentScopeProvenanceCompatibility : Fixture
{
    [Fact]
    public async Task LegacyScopedAndManualResultsAndCallbacksRetainTheirContracts()
    {
        TempFile(@"left\first.tmp");
        TempFile(@"right\second.tmp");
        var left = Path.Combine(Temp, "left");
        var right = Path.Combine(Temp, "right");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), new TestClock(Now));
        var bound = await scanner.BindScopeAsync([new(left, [CleanMode.General]), new(right, [CleanMode.General])]);
        Assert.Equal(ScanScopeStatus.Success, bound.Status);
        using var scope = Assert.IsAssignableFrom<WindowsScanScope>(bound.Scope);
        var scopedProgress = new List<ScanProgress>();
        var accepted = await scanner.ScanScopedAsync(scope, CleanMode.General, [1, 0],
            progress: new InlineProgress<ScanProgress>(scopedProgress.Add));
        Assert.Equal(ScanScopeStatus.Success, accepted.Status);
        var scan = Assert.IsType<ScanResult>(accepted.Scan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Assert.Equal(new[] { "second.tmp", "first.tmp" }, scan.Items.Select(i => i.Name).ToArray());
        Assert.Contains(scopedProgress, entry => entry.EntriesVisited == 2);
        Assert.All(scopedProgress, entry => Assert.Equal(0, entry.CandidatesFound));
        Assert.All(scan.Items, item => Assert.False(item.RecyclingAvailable));
        Assert.Equal(new[] { "Scan", "Status" }, typeof(ScopedScanResult).GetProperties().Select(p => p.Name).Order().ToArray());
        var (status, value) = accepted;
        Assert.Equal(accepted, new ScopedScanResult(status, value));
        Assert.Equal(accepted.GetHashCode(), new ScopedScanResult(status, value).GetHashCode());
        Assert.NotEqual(accepted, new ScopedScanResult(ScanScopeStatus.Refused, value));

        var partialProgress = new List<ScanProgress>();
        var partial = await scanner.ScanScopedAsync(scope, CleanMode.General, [1, 0],
            limits: new ScanLimits(1, 100, TimeSpan.FromSeconds(10)),
            progress: new InlineProgress<ScanProgress>(partialProgress.Add));
        Assert.Equal(ScanScopeStatus.Success, partial.Status);
        Assert.Equal(ScanStatus.Partial, partial.Scan!.Status);
        Assert.Single(partial.Scan.Items);
        Assert.All(partialProgress, entry => Assert.Equal(0, entry.CandidatesFound));
        var refused = await scanner.ScanScopedAsync(scope, CleanMode.AiDev, [0]);
        Assert.Equal(new ScopedScanResult(ScanScopeStatus.Refused, null), refused);

        var manualProgress = new List<ManualScanProgress>();
        var plan = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [right, left]));
        Assert.Equal(ScanStatus.Complete, plan.Status);
        var manual = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(plan.Plan),
            progress: new InlineProgress<ManualScanProgress>(manualProgress.Add));
        Assert.Equal(ScanStatus.Complete, manual.Status);
        Assert.Equal(2, manual.Items.Length);
        Assert.Contains(manualProgress, entry => entry.Totals.CandidatesFound > 0);

    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

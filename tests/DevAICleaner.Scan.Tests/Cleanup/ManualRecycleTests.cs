using DevAICleaner.Core;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.Cleanup;

public sealed class ManualRecycleTests : Fixture
{
    private readonly string target;
    private readonly string neighbor;
    private readonly string settings;
    private readonly WindowsScanner scanner;

    public ManualRecycleTests()
    {
        var drive = new DriveInfo(Path.GetPathRoot(Temp)!);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat);
        for (var dir = new DirectoryInfo(Temp); dir is not null; dir = dir.Parent)
            Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        target = Path.Combine(Temp, "observed.tmp");
        neighbor = Path.Combine(Temp, "neighbor.bin");
        Write(neighbor, "neighbor");
        var prefs = Path.Combine(Root, "prefs");
        settings = Path.Combine(prefs, "settings.json");
        Write(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        scanner = WindowsScanner.CreateIsolatedPermanentScanner(new(Temp, [prefs], settings), new TestClock(Now));
    }

    [Theory]
    [InlineData("changed", "Changed")]
    [InlineData("fresh", "Changed")]
    [InlineData("stream", "Protected")]
    [InlineData("git", "Protected")]
    [InlineData("policy", "PolicyChanged")]
    [InlineData("configured-protection", "PolicyChanged")]
    [InlineData("long", "Ineligible")]
    public async Task CurrentExclusionsPreventHandoff(string condition, string reason)
    {
        var path = condition == "long"
            ? Path.Combine(Temp, new string('a', 100), new string('b', 100), new string('c', 100), "observed.tmp")
            : target;
        var (plan, item) = await Observe(path);
        switch (condition)
        {
            case "changed": File.AppendAllText(path, " changed"); break;
            case "fresh": File.SetLastWriteTimeUtc(path, Now.UtcDateTime); break;
            case "stream": File.WriteAllText(path + ":synthetic", "owned test stream"); break;
            case "git": Directory.CreateDirectory(Path.Combine(Temp, ".git")); break;
            case "policy":
                Write(settings, """{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
                break;
            case "configured-protection":
                Write(settings, System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { Temp }
                }));
                break;
        }

        var handoffs = 0;
        var result = await scanner.RecycleManualAsync(plan, item, static action => action(), default,
            (_, _, _) => { handoffs++; return Reply(RecycleStatus.Uncertain); });

        Assert.Equal(0, handoffs);
        Assert.Equal(path, result.Path);
        Assert.Equal(ManualRecycleStatus.Rejected, result.Status);
        Assert.Equal(reason, result.Reason.ToString());
        Assert.Equal(condition is "policy" or "configured-protection", result.StopsBatch);
        Assert.Equal("neighbor", File.ReadAllText(neighbor));
    }

    [Theory]
    [InlineData("forged", "InvalidObservation")]
    [InlineData("superseded", "InvalidObservation")]
    [InlineData("cancelled", "Cancelled")]
    public async Task OnlyTheLatestOriginalCandidateCanReachTheTransport(string condition, string reason)
    {
        var (plan, item) = await Observe(target);
        using var cancel = new CancellationTokenSource();
        if (condition == "forged")
            item = new CleanItem(item.FullPath, item.Rule, item.Kind, item.Identity, item.EstimatedBytes,
                item.LastWriteTimeUtc, item.Snapshot, item.InspectionReason);
        if (condition == "superseded")
            Assert.Equal(ScanStatus.Complete, (await scanner.ScanManualAsync(plan)).Status);
        if (condition == "cancelled")
            cancel.Cancel();

        var handoffs = 0;
        var result = await scanner.RecycleManualAsync(plan, item, static action => action(), cancel.Token,
            (_, _, _) => { handoffs++; return Reply(RecycleStatus.Uncertain); });

        Assert.Equal(0, handoffs);
        Assert.Equal(ManualRecycleStatus.NotProcessed, result.Status);
        Assert.Equal(reason, result.Reason.ToString());
        Assert.True(result.StopsBatch);
        Assert.Equal("fixture", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("approved", "Recycled", "None", false)]
    [InlineData("denied", "NotProcessed", "CommitRefused", true)]
    [InlineData("superseded", "NotProcessed", "InvalidObservation", true)]
    [InlineData("changed", "Rejected", "Changed", false)]
    [InlineData("cancelled", "CancelledOriginalVerified", "Cancelled", true)]
    public async Task LivePreDeleteCallbackOwnsTheOnlyAdmission(string condition, string status, string reason, bool stop)
    {
        var (plan, item) = await Observe(target);
        using var cancel = new CancellationTokenSource();
        var gateCalls = 0;
        var attemptsBeforeCallback = -1;
        string? handedOff = null;
        bool? admitted = null;
        bool? duplicate = null;
        var result = await scanner.RecycleManualAsync(plan, item, action =>
        {
            gateCalls++;
            if (condition != "denied")
                action();
        }, cancel.Token, async (path, approve, _) =>
        {
            handedOff = path;
            if (condition == "superseded")
                await scanner.ScanManualAsync(plan);
            if (condition == "changed")
                File.AppendAllText(path, " changed");
            if (condition == "cancelled")
                cancel.Cancel();
            attemptsBeforeCallback = gateCalls;
            admitted = approve();
            if (condition == "approved")
                duplicate = approve();
            return admitted == true ? new(RecycleStatus.Recycled, "Recibo sintético.") :
                new(RecycleStatus.AdmissionRefused, "Rechazo sintético.");
        });

        Assert.Equal(target, handedOff);
        Assert.Equal(0, attemptsBeforeCallback);
        Assert.Equal(condition == "approved", admitted);
        if (condition == "approved")
            Assert.False(duplicate);
        Assert.Equal(condition is "changed" or "cancelled" ? 0 : 1, gateCalls);
        Assert.Equal(status, result.Status.ToString());
        Assert.Equal(reason, result.Reason.ToString());
        Assert.Equal(stop, result.StopsBatch);
        Assert.Equal(condition == "changed" ? "fixture changed" : "fixture", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("refused", "RefusedOriginalVerified", false)]
    [InlineData("aborted", "CancelledOriginalVerified", true)]
    [InlineData("aborted-changed", "Indeterminate", true)]
    [InlineData("refused-changed", "Indeterminate", true)]
    [InlineData("refused-after-admission", "Indeterminate", true)]
    [InlineData("missing-receipt", "Indeterminate", true)]
    [InlineData("receipt-without-admission", "Indeterminate", true)]
    [InlineData("late-stop-with-receipt", "Recycled", true)]
    public async Task TerminalOutcomeRequiresTheRightEvidence(string condition, string status, bool stop)
    {
        var (plan, item) = await Observe(target);
        using var cancel = new CancellationTokenSource();
        var result = await scanner.RecycleManualAsync(plan, item, static action => action(), cancel.Token,
            (path, approve, _) =>
            {
                if (condition is "aborted" or "aborted-changed" or "missing-receipt" or "refused-after-admission" or "late-stop-with-receipt")
                    approve();
                if (condition == "late-stop-with-receipt")
                    cancel.Cancel();
                if (condition.EndsWith("-changed", StringComparison.Ordinal))
                    File.AppendAllText(path, " replacement evidence");
                return Reply(condition switch
                {
                    "refused" or "refused-changed" or "refused-after-admission" => RecycleStatus.Refused,
                    "aborted" or "aborted-changed" => RecycleStatus.Cancelled,
                    "missing-receipt" => RecycleStatus.Uncertain,
                    _ => RecycleStatus.Recycled
                });
            });

        Assert.Equal(target, result.Path);
        Assert.Equal(status, result.Status.ToString());
        Assert.Equal(stop, result.StopsBatch);
        Assert.Equal("neighbor", File.ReadAllText(neighbor));
    }

    [Fact]
    public async Task CancellationDoesNotReleaseTheBatchBeforeTheTransportSettles()
    {
        var (plan, item) = await Observe(target);
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<RecycleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = scanner.RecycleManualAsync(plan, item, static action => action(), cancel.Token, (_, _, _) =>
        {
            entered.SetResult();
            return settled.Task;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel.Cancel();
            Assert.False(pending.IsCompleted);
            var other = await scanner.RecycleManualAsync(plan, item, static action => action(), default,
                (_, _, _) => Reply(RecycleStatus.Uncertain));
            Assert.Equal(ManualPermanentReason.Busy, other.Reason);
        }
        finally { settled.SetResult(new(RecycleStatus.Cancelled, "Cancelación sintética.")); }
        Assert.Equal(ManualRecycleStatus.CancelledOriginalVerified, (await pending).Status);
    }

    private async Task<(ManualScanPlan Plan, CleanItem Item)> Observe(string path)
    {
        Assert.Equal(path, TempFile(Path.GetRelativePath(Temp, path)));
        var setup = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [Temp]));
        Assert.Equal(ScanStatus.Complete, setup.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var scan = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var item = Assert.Single(scan.Items);
        Assert.Equal(path, item.FullPath);
        return (plan, item);
    }

    private static Task<RecycleResult> Reply(RecycleStatus status) => Task.FromResult(new RecycleResult(status, "Respuesta sintética."));
}

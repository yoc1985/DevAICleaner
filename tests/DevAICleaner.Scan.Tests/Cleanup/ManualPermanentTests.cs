using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.Cleanup;

public sealed class ManualPermanentTests : Fixture
{
    private static readonly byte[] TargetBytes = [3, 1, 4, 1];
    private static readonly byte[] NeighborBytes = [2, 7, 1, 8];
    private readonly string target;
    private readonly string neighbor;
    private readonly string prefs;
    private readonly ScanProtectionContext isolated;

    public ManualPermanentTests()
    {
        var scratch = Path.GetFullPath(Assert.IsType<string>(
            Environment.GetEnvironmentVariable("DEVAICLEANER_TEST_SCRATCH")));
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" })
            Assert.Equal(scratch, Environment.GetEnvironmentVariable(name), ignoreCase: true);
        Assert.Equal(scratch, Path.GetDirectoryName(Root), ignoreCase: true);
        Assert.Equal(DriveType.Fixed, new DriveInfo(Path.GetPathRoot(scratch)!).DriveType);
        Assert.Equal("NTFS", new DriveInfo(Path.GetPathRoot(scratch)!).DriveFormat);
        for (var dir = new DirectoryInfo(Temp); dir is not null; dir = dir.Parent)
            Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        target = Path.Combine(Temp, "observed.tmp");
        neighbor = Path.Combine(Temp, "neighbor.bin");
        prefs = Directory.CreateDirectory(Path.Combine(Root, "prefs")).FullName;
        isolated = new ScanProtectionContext(Temp, [prefs], Path.Combine(prefs, "settings.json"));
        Assert.Equal(Temp, isolated.TempRoot.Value);
        Assert.Equal(Path.Combine(prefs, "settings.json"), isolated.SettingsFile!.Value.Value);
        CreateOwned(neighbor, NeighborBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletesOnlyTheExistingObservedFile(bool longPath)
    {
        var path = longPath
            ? Path.Combine(Temp, new string('a', 100), new string('b', 100), new string('c', 100), "observed.tmp")
            : target;
        Assert.Equal(longPath, path.Length > 260);
        var (scanner, plan, item) = await Observe(path);
        Assert.Equal(TargetBytes, File.ReadAllBytes(path));

        var outcome = await scanner.DeletePermanentManualAsync(plan, item);

        Assert.Equal(path, outcome.Path);
        Assert.Equal(ManualPermanentStatus.Deleted, outcome.Status);
        Assert.Equal(ManualPermanentReason.None, outcome.Reason);
        Assert.Throws<FileNotFoundException>(() => File.GetAttributes(path));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    [Theory]
    [InlineData("changed", ManualPermanentReason.Changed)]
    [InlineData("missing", ManualPermanentReason.Missing)]
    [InlineData("locked", ManualPermanentReason.Contended)]
    [InlineData("delete-not-shared", ManualPermanentReason.Contended)]
    [InlineData("read-only", ManualPermanentReason.Protected)]
    [InlineData("alternate-stream", ManualPermanentReason.Protected)]
    [InlineData("git", ManualPermanentReason.Protected)]
    [InlineData("catalog", ManualPermanentReason.Protected)]
    [InlineData("legacy", ManualPermanentReason.Protected)]
    [InlineData("cancelled", ManualPermanentReason.Cancelled)]
    public async Task RefusesChangedConditions(string condition, ManualPermanentReason reason)
    {
        var (scanner, plan, item) = await Observe(target);
        using var cancel = new CancellationTokenSource();
        FileStream? blocker = null;
        var moved = Path.Combine(Temp, "moved.bin");
        try
        {
            switch (condition)
            {
                case "changed":
                    File.AppendAllText(target, "new");
                    break;
                case "missing":
                    File.Move(target, moved);
                    break;
                case "locked":
                    blocker = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None);
                    break;
                case "delete-not-shared":
                    blocker = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                    break;
                case "read-only":
                    File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
                    break;
                case "alternate-stream":
                    CreateOwned(target + ":notes", NeighborBytes);
                    break;
                case "git":
                    Directory.CreateDirectory(Path.Combine(Temp, ".git"));
                    break;
                case "catalog":
                    var store = new DetectionCatalogStore(prefs);
                    var original = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
                    Assert.Equal(CatalogStatus.Ready,
                        store.Save(original, original.Catalog.WithAdditionalProtectedPaths([target])).Status);
                    break;
                case "legacy":
                    CreateOwned(Path.Combine(prefs, "settings.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { target } }));
                    break;
                case "cancelled":
                    cancel.Cancel();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(condition));
            }
            var outcome = await scanner.DeletePermanentManualAsync(plan, item, cancel.Token);
            Assert.Equal(target, outcome.Path);
            Assert.Equal(condition == "cancelled" ? ManualPermanentStatus.NotProcessed : ManualPermanentStatus.Rejected,
                outcome.Status);
            Assert.Equal(reason, outcome.Reason);
            if (condition is "catalog" or "legacy")
                Assert.True(outcome.StopsBatch);
        }
        finally
        {
            blocker?.Dispose();
        }
        var expected = condition == "changed" ? TargetBytes.Concat("new"u8.ToArray()).ToArray() : TargetBytes;
        Assert.Equal(expected, File.ReadAllBytes(condition == "missing" ? moved : target));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
        if (condition == "alternate-stream")
            Assert.Equal(NeighborBytes, File.ReadAllBytes(target + ":notes"));
    }

    [Fact]
    public async Task RefusesObservationsFromAnotherPlanOrScanner()
    {
        var (scanner, plan, item) = await Observe(target);
        var other = WindowsScanner.CreateIsolatedPermanentScanner(isolated, new TestClock(Now));
        Assert.Equal(ManualPermanentReason.InvalidObservation,
            (await other.DeletePermanentManualAsync(plan, item)).Reason);
        var second = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [Temp]));
        var otherPlan = Assert.IsAssignableFrom<ManualScanPlan>(second.Plan);
        var fresh = await scanner.ScanManualAsync(otherPlan);
        AssertOwned(fresh, target);
        Assert.Equal(ManualPermanentReason.InvalidObservation,
            (await scanner.DeletePermanentManualAsync(otherPlan, item)).Reason);
        Assert.Equal(ManualPermanentReason.InvalidObservation,
            (await scanner.DeletePermanentManualAsync(plan, item)).Reason);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task OriginalCustomTmpObservationIsNotAnActionCandidate()
    {
        CreateOwned(target, TargetBytes);
        File.SetLastWriteTimeUtc(target, Now.AddDays(-2).UtcDateTime);
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(isolated, new TestClock(Now));
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "fixture", "*.tmp", 0, 5))
        ]);
        var setup = await scanner.PrepareCatalogManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [Temp]), catalog);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        Assert.Equal(Temp, Assert.Single(setup.Roots).SearchPath);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var scan = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var item = Assert.Single(scan.Items);
        Assert.Equal(target, item.FullPath);
        Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
        Assert.Equal(TargetBytes, File.ReadAllBytes(item.FullPath));

        Assert.Equal(ManualPermanentReason.Ineligible, (await scanner.DeletePermanentManualAsync(plan, item)).Reason);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    [Fact]
    public async Task PublicReadContextCannotRedirectThePermanentScope()
    {
        CreateOwned(target, TargetBytes);
        File.SetLastWriteTimeUtc(target, Now.AddDays(-2).UtcDateTime);
        var scanner = new WindowsScanner(isolated, new TestClock(Now));
        var setup = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [Temp]));
        Assert.Equal(ScanStatus.Complete, setup.Status);
        Assert.Equal(Temp, Assert.Single(setup.Roots).SearchPath);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var item = AssertOwned(await scanner.ScanManualAsync(plan), target);

        Assert.Equal(ManualPermanentReason.InvalidObservation,
            (await scanner.DeletePermanentManualAsync(plan, item)).Reason);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task RefusesIfCatalogRevisionChangesEvenWithoutANewExclusion()
    {
        var (scanner, plan, item) = await Observe(target);
        var store = new DetectionCatalogStore(prefs);
        var original = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.Equal(CatalogStatus.Ready, store.Save(original, original.Catalog).Status);

        var outcome = await scanner.DeletePermanentManualAsync(plan, item);

        Assert.Equal(ManualPermanentReason.PolicyChanged, outcome.Reason);
        Assert.True(outcome.StopsBatch);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    [Fact]
    public async Task RefusesPartialScanEvenWhenItContainsAnOwnedCandidate()
    {
        var second = Path.Combine(Temp, "second.tmp");
        CreateOwned(second, TargetBytes);
        CreateOwned(target, TargetBytes);
        File.SetLastWriteTimeUtc(second, Now.AddDays(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(target, Now.AddDays(-2).UtcDateTime);
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(isolated, new TestClock(Now));
        var request = new ManualScanRequest(CleanMode.General, ManualScopeKind.Folders, [Temp],
            limits: new ScanLimits(100, 1, TimeSpan.FromSeconds(30)));
        var setup = await scanner.PrepareManualAsync(request);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        Assert.Equal(Temp, Assert.Single(setup.Roots).SearchPath);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var scan = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Partial, scan.Status);
        var item = Assert.Single(scan.Items);
        Assert.Contains(item.FullPath, new[] { target, second });
        Assert.Equal(TargetBytes, File.ReadAllBytes(item.FullPath));

        Assert.Equal(ManualPermanentReason.InvalidObservation,
            (await scanner.DeletePermanentManualAsync(plan, item)).Reason);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
        Assert.Equal(TargetBytes, File.ReadAllBytes(second));
    }

    [Fact]
    public async Task CancellationWhileActionHandleIsOpenDoesNotDetachWorkerOrAdmitAnotherAction()
    {
        using var clock = new PausedClock();
        var (scanner, plan, item) = await Observe(target, clock);
        clock.Arm();
        using var cancel = new CancellationTokenSource();
        var action = scanner.DeletePermanentManualAsync(plan, item, cancel.Token);
        try
        {
            await clock.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15));
            cancel.Cancel();
            Assert.False(action.IsCompleted);
            Assert.Equal(ManualPermanentReason.Busy, (await scanner.DeletePermanentManualAsync(plan, item)).Reason);
        }
        finally
        {
            clock.Release.Set();
            await action;
        }
        Assert.Equal(ManualPermanentReason.Cancelled, (await action).Reason);
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    [Fact]
    public async Task InternalDispatcherRefusalReturnsNoPermissionToCommitLater()
    {
        var (scanner, plan, item) = await Observe(target);
        Action? late = null;

        var outcome = await scanner.DeletePermanentManualAsync(plan, item, commit => late = commit,
            CancellationToken.None);

        Assert.Equal(ManualPermanentStatus.NotProcessed, outcome.Status);
        Assert.Equal(ManualPermanentReason.CommitRefused, outcome.Reason);
        Assert.True(outcome.StopsBatch);
        Assert.IsType<Action>(late)();
        Assert.Equal(TargetBytes, File.ReadAllBytes(target));
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    [Fact]
    public async Task ReadOnlyRenewalDoesNotReplaceTheOriginalObservation()
    {
        var (scanner, plan, item) = await Observe(target);
        Assert.Equal(new ScanRevalidation(true, null), await scanner.RevalidateManualAsync(plan, item));
        Assert.Equal(ManualPermanentStatus.Deleted, (await scanner.DeletePermanentManualAsync(plan, item)).Status);
        Assert.Equal(NeighborBytes, File.ReadAllBytes(neighbor));
    }

    private async Task<(WindowsScanner Scanner, ManualScanPlan Plan, CleanItem Item)> Observe(string path,
        TimeProvider? clock = null)
    {
        CreateOwned(path, TargetBytes);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-2).UtcDateTime);
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(isolated, clock ?? new TestClock(Now));
        var setup = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [Temp]));
        Assert.Equal(ScanStatus.Complete, setup.Status);
        Assert.Equal(Temp, Assert.Single(setup.Roots).SearchPath);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        return (scanner, plan, AssertOwned(await scanner.ScanManualAsync(plan), path));
    }

    private static CleanItem AssertOwned(ScanResult scan, string path)
    {
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var item = Assert.Single(scan.Items);
        Assert.Equal(path, item.FullPath);
        Assert.Equal(CandidateKind.StaleUserTemporaryFile, item.Kind);
        Assert.Equal(TargetBytes, File.ReadAllBytes(item.FullPath));
        return item;
    }

    private static void CreateOwned(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
    }

    private sealed class PausedClock : TimeProvider, IDisposable
    {
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new(false);
        private int armed;
        internal void Arm() => Volatile.Write(ref armed, 2);

        public override DateTimeOffset GetUtcNow()
        {
            // The action's first age check uses the read-only handle; its second uses the DELETE handle.
            if (Volatile.Read(ref armed) > 0 && Interlocked.Decrement(ref armed) == 0)
            {
                Paused.SetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Test did not release its paused age check.");
            }
            return Now;
        }

        public void Dispose() => Release.Dispose();
    }
}

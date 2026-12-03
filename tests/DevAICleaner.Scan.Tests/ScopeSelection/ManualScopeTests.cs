using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.ScopeSelection;

public sealed class ManualScopeTests : Fixture
{
    [Fact]
    public async Task VerifiedVolumeRootIsManualOnlyAndGeneralTraversesOnlyFixtureTemp()
    {
        var scanner = Scanner();
        var drive = Path.GetPathRoot(Temp)!;
        var file = TempFile("old.tmp");
        var outside = Path.Combine(Root, "not-user-temp", "also-old.tmp");
        Write(outside, "synthetic");
        File.SetLastWriteTimeUtc(outside, Now.AddDays(-2).UtcDateTime);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Volumes, [drive]));
        Assert.Equal(ScanStatus.Complete, preview.Status);
        Assert.Equal(Temp, Assert.Single(preview.Roots).SearchPath);
        var result = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(preview.Plan));
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(file, Assert.Single(result.Items).FullPath);
        Assert.Equal(1, result.EntriesVisited);
        Assert.Equal(ScanScopeStatus.Refused, (await scanner.BindScopeAsync([new(drive, [CleanMode.AiDev])])).Status);
        var legacy = await scanner.ScanAsync(Development(drive));
        Assert.Empty(legacy.Items);
        Assert.Equal(0, legacy.EntriesVisited);
        Assert.Equal(1, legacy.Omissions[SkipReason.InvalidRoot]);
    }

    [Fact]
    public async Task WholePcIsFrozenAndReportsRemovedUnsupportedAndNewVolumes()
    {
        var left = Directory.CreateDirectory(Path.Combine(Temp, "left")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(Temp, "right")).FullName;
        var added = Directory.CreateDirectory(Path.Combine(Temp, "added")).FullName;
        var good = TempFile(@"left\good.tmp");
        TempFile(@"right\lost.tmp");
        TempFile(@"added\new.tmp");
        ManualVolume[] inventory = [new(@"X:\", left), new(@"Y:\", right), new(@"Z:\", null)];
        var reads = 0;
        var scanner = WithInventory(() => { reads++; return inventory; });
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));
        Assert.Equal(ScanStatus.Partial, preview.Status);
        Assert.Contains(preview.Roots, root => root.Selection == @"Z:\" && root.Omission == SkipReason.UnsupportedVolume);
        Directory.Move(right, right + "-gone");
        TempFile(@"right\replacement.tmp");
        inventory = [new(@"X:\", left), new(@"W:\", added)];
        var progress = new List<ManualScanProgress>();
        var result = await scanner.ScanManualAsync(preview.Plan!, progress: new InlineProgress(progress.Add));
        Assert.Equal(1, reads);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(good, Assert.Single(result.Items).FullPath);
        Assert.True(result.Omissions.ContainsKey(SkipReason.ObjectChanged));
        Assert.Contains(progress, item => item.Selection == @"X:\" && item.RootIndex == 1 && item.RootCount == 2);
        Assert.Contains(progress, item => item.Selection == @"Y:\" && item.RootIndex == 2 && item.RootCount == 2);
    }

    [Fact]
    public async Task OverlappingFolderSelectionIsOmittedOnceByPhysicalContainment()
    {
        var file = TempFile(@"inside\old.tmp");
        var scanner = Scanner();
        var preview = await scanner.PrepareManualAsync(
            new(CleanMode.General, ManualScopeKind.Folders, [Path.GetDirectoryName(file)!, Temp]));
        Assert.Equal(ScanStatus.Complete, preview.Status);
        Assert.Contains(preview.Roots, root => root.Omission == SkipReason.DuplicateRoot);
        var result = await scanner.ScanManualAsync(preview.Plan!);
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(file, Assert.Single(result.Items).FullPath);
        Assert.Equal(2, result.EntriesVisited);
    }

    [Theory]
    [InlineData(true, SkipReason.EntryLimit)]
    [InlineData(false, SkipReason.CandidateLimit)]
    public async Task EntriesAndCandidatesAreGloballyBoundedAcrossSimulatedVolumes(bool entryBound, SkipReason reason)
    {
        var first = TempFile(@"one\first.tmp");
        var second = TempFile(@"two\second.tmp");
        var scanner = WithInventory(() => [new(@"X:\", Path.GetDirectoryName(first)), new(@"Y:\", Path.GetDirectoryName(second))]);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer,
            limits: new(entryBound ? 1 : 10, entryBound ? 10 : 1, TimeSpan.FromSeconds(10))));
        Assert.Equal(ScanStatus.Complete, preview.Status);
        var result = await scanner.ScanManualAsync(preview.Plan!);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(first, Assert.Single(result.Items).FullPath);
        Assert.Equal(1, result.Omissions[reason]);
        Assert.Equal(entryBound ? 1 : 2, result.EntriesVisited);
    }

    [Fact]
    public async Task ProtectedAncestorAndAmbiguousOrNetworkSelectionsCannotBeRoots()
    {
        var file = TempFile(@"private\child\old.tmp");
        var scanner = Scanner(Path.Combine(Temp, "private"));
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Folders,
            [Path.GetDirectoryName(file)!, @"\\server\share", Temp + @"\..\Temp"]));
        Assert.Equal(ScanStatus.Refused, preview.Status);
        Assert.Null(preview.Plan);
        Assert.Equal(2, preview.Roots.Count(root => root.Omission == SkipReason.InvalidRoot));
        Assert.Contains(preview.Roots, root => root.Omission == SkipReason.ProtectedPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVolumeLostAfterItsTurnCannotPublishItsPreviousObservations(bool hitLimit)
    {
        var lost = TempFile(@"left\lost.tmp");
        var kept = TempFile(@"right\kept.tmp");
        var left = Path.GetDirectoryName(lost)!;
        var scanner = WithInventory(() => [new(@"X:\", left), new(@"Y:\", Path.GetDirectoryName(kept))]);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer,
            limits: hitLimit ? new(1, 10, TimeSpan.FromSeconds(10)) : null));
        var moved = false;
        var result = await scanner.ScanManualAsync(preview.Plan!, progress: new InlineProgress(update =>
        {
            if (update.RootIndex != 2 || moved)
                return;
            moved = true;
            Directory.Move(left, left + "-gone");
        }));
        Assert.True(moved);
        Assert.Equal(ScanStatus.Partial, result.Status);
        if (hitLimit)
        {
            Assert.Empty(result.Items);
            Assert.Equal(1, result.Omissions[SkipReason.EntryLimit]);
        }
        else
            Assert.Equal(kept, Assert.Single(result.Items).FullPath);
        Assert.Equal(1, result.Omissions[SkipReason.ObjectChanged]);
        Assert.Equal(hitLimit ? 0 : new FileInfo(kept).Length, result.EstimatedBytes);
    }

    [Fact]
    public async Task ExplicitVolumesNeverAddUnselectedRootsAndReportInvalidSelections()
    {
        var one = TempFile(@"a\one.tmp");
        var two = TempFile(@"b\two.tmp");
        var unselected = TempFile(@"c\unselected.tmp");
        var scanner = WithInventory(() => [new(@"X:\", Path.GetDirectoryName(one)),
            new(@"Y:\", Path.GetDirectoryName(two)), new(@"Z:\", Path.GetDirectoryName(unselected))]);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.Volumes,
            [@"X:\", @"Y:\", @"Z:\child", @"\\host\share", @"W:\"]));
        Assert.Equal(ScanStatus.Partial, preview.Status);
        Assert.Equal(2, preview.Roots.Count(root => root.Omission == SkipReason.InvalidRoot));
        Assert.Contains(preview.Roots, root => root.Selection == @"W:\" && root.Omission == SkipReason.UnsupportedVolume);
        var result = await scanner.ScanManualAsync(preview.Plan!);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal([one, two], result.Items.Select(item => item.FullPath).ToArray());
    }

    [Fact]
    public async Task GlobalElapsedBudgetDoesNotRestartAtTheNextVolume()
    {
        var first = TempFile(@"first\first.tmp");
        var second = TempFile(@"other\other.tmp");
        var clock = new ManualClock();
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), clock,
            () => [new(@"X:\", Path.GetDirectoryName(first)), new(@"Y:\", Path.GetDirectoryName(second))]);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer,
            limits: new(100, 100, TimeSpan.FromSeconds(10))));
        var result = await scanner.ScanManualAsync(preview.Plan!, progress: new InlineProgress(update =>
        {
            if (update.RootIndex == 2)
                clock.ElapsedSeconds = 10;
        }));
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(1, result.Omissions[SkipReason.ElapsedLimit]);
        Assert.Equal(first, Assert.Single(result.Items).FullPath);
        Assert.Equal(1, result.EntriesVisited);
    }

    [Fact]
    public async Task BroadScanDoesNotFollowReparsePointsOrEnterProtectedProfileTrees()
    {
        var projects = Directory.CreateDirectory(Path.Combine(Root, "work")).FullName;
        var profiles = Directory.CreateDirectory(Path.Combine(projects, "profiles")).FullName;
        Write(Path.Combine(profiles, "other-user", "secret.txt"), "synthetic");
        Directory.CreateSymbolicLink(Path.Combine(projects, "link"), Temp);
        Write(Path.Combine(projects, "readme.txt"), "synthetic");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [profiles]), new TestClock(Now),
            () => [new(@"X:\", projects)]);
        var preview = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.WholeComputer));
        var result = await scanner.ScanManualAsync(preview.Plan!);
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(3, result.EntriesVisited);
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.ProtectedPath]);
        Assert.Equal(1, result.Omissions[SkipReason.ReparsePoint]);
    }

    [Fact]
    public async Task AnExplicitFolderCannotBypassAnUnsafeAncestor()
    {
        var file = TempFile(@"unsafe\descendant\old.tmp");
        var unsafeFolder = Path.Combine(Temp, "unsafe");
        File.SetAttributes(unsafeFolder, File.GetAttributes(unsafeFolder) | FileAttributes.System);
        var preview = await Scanner().PrepareManualAsync(
            new(CleanMode.General, ManualScopeKind.Folders, [Path.GetDirectoryName(file)!]));
        Assert.Equal(ScanStatus.Refused, preview.Status);
        Assert.Equal(SkipReason.UnsafeFile, Assert.Single(preview.Roots).Omission);
    }

    [Fact]
    public async Task CancellationDoesNotReleaseTheManualAndMcpSharedSlotEarly()
    {
        TempFile("old.tmp");
        var scanner = Scanner();
        var request = new ManualScanRequest(CleanMode.General, ManualScopeKind.Folders, [Temp]);
        var preview = await scanner.PrepareManualAsync(request);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(5);
        var callbacks = 0;
        var scan = scanner.ScanManualAsync(preview.Plan!, cancellation.Token, new InlineProgress(_ =>
        {
            if (Interlocked.Increment(ref callbacks) != 1)
                return;
            entered.SetResult();
            Assert.True(release.Wait(watchdog));
        }));
        try
        {
            await entered.Task.WaitAsync(watchdog);
            cancellation.Cancel();
            var stopped = await scan.WaitAsync(watchdog);
            Assert.Equal(ScanStatus.Cancelled, stopped.Status);
            Assert.Empty(stopped.Items);
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            Assert.Equal(ScanScopeStatus.Busy, (await scanner.BindScopeAsync([new(Temp, [CleanMode.General])])).Status);
            Assert.Equal(SkipReason.ScanBusy, (await scanner.PrepareManualAsync(request)).Failure);
            Assert.Equal(1, (await scanner.ScanAsync(General(Temp))).Omissions[SkipReason.ScanBusy]);
            release.Set();
            await draining.WaitAsync(watchdog);
            Assert.Equal(1, callbacks);
            Assert.Equal(ScanStatus.Complete, (await scanner.ScanManualAsync(preview.Plan!)).Status);
        }
        finally
        {
            release.Set();
            await scan.WaitAsync(watchdog);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public long ElapsedSeconds { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => ElapsedSeconds;
        public override long TimestampFrequency => 1;
    }

    private WindowsScanner WithInventory(Func<IReadOnlyList<ManualVolume>> snapshot) =>
        new(new ScanProtectionContext(Temp, []), new TestClock(Now), snapshot);

    private sealed class InlineProgress(Action<ManualScanProgress> report) : IProgress<ManualScanProgress>
    {
        public void Report(ManualScanProgress value) => report(value);
    }
}

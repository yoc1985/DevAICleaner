using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace DevAICleaner.Scan.Tests;

public sealed partial class ScannerTests : Fixture
{
    [Fact]
    public async Task TempAgeIsExclusiveAndLogicalBytesAreLong()
    {
        var old = TempFile("old.tmp", Now.AddHours(-25));
        using (var stream = File.OpenWrite(old))
        {
            Assert.NotEqual(0, DeviceIoControl(stream.SafeFileHandle, 0x900C4, 0, 0, 0, 0, out _, 0));
            stream.SetLength(4_300_000_000L);
        }
        File.SetLastWriteTimeUtc(old, Now.AddHours(-25).UtcDateTime);
        TempFile("boundary.tmp", Now.AddHours(-24));
        TempFile("recent.tmp", Now.AddHours(-1));

        var result = await Scanner().ScanAsync(General(Temp));
        Assert.True(result.Items.Length == 1, $"{result.Status}: {string.Join(", ", result.Omissions)}; visited={result.EntriesVisited}");
        var item = Assert.Single(result.Items);
        Assert.Equal(old, item.FullPath, ignoreCase: true);
        Assert.Equal(4_300_000_000L, item.EstimatedBytes);
        Assert.Equal(item.EstimatedBytes, result.EstimatedBytes);
        Assert.Equal(Now.AddHours(-25), item.LastWriteTimeUtc);
        Assert.NotEqual(default, item.Identity);
        Assert.Equal(CandidateKind.StaleUserTemporaryFile, item.Kind);
        Assert.False(item.RecyclingAvailable);
        Assert.Equal(2, result.Omissions[SkipReason.NotOldEnough]);
        Assert.Equal(ScanStatus.Complete, result.Status);
    }

    [Fact]
    public async Task RootAndDescendantProtectionsDoNotMatchSiblingPrefixes()
    {
        var locked = Directory.CreateDirectory(Path.Combine(Temp, "protected")).FullName;
        var sibling = Directory.CreateDirectory(locked + "-sibling").FullName;
        TempFile(@"protected\secret.tmp");
        var visible = TempFile(@"protected-sibling\visible.tmp");
        TempFile("credentials.tmp");
        TempFile(@"sessions\active.tmp");

        var scanner = Scanner(locked);
        var root = await scanner.ScanAsync(General(locked));
        Assert.Empty(root.Items);
        Assert.Equal(1, root.Omissions[SkipReason.ProtectedPath]);
        var result = await scanner.ScanAsync(General(Temp, sibling));
        Assert.Equal(visible, Assert.Single(result.Items).FullPath, ignoreCase: true);
        Assert.True(result.Omissions[SkipReason.ProtectedPath] >= 3);
    }

    [Fact]
    public async Task ExplicitScopeDoesNotIncludeAdjacentPaths()
    {
        var notTemp = Path.Combine(Root, "Temp-sibling");
        Write(Path.Combine(notTemp, "wrong.tmp"), "fixture");
        var result = await Scanner().ScanAsync(General(notTemp, Root));
        Assert.Empty(result.Items);
        Assert.Equal(2, result.Omissions[SkipReason.OutsideRuleScope]);
    }

    [Theory]
    [InlineData(@"\\localhost\C$\Temp")]
    [InlineData(@"\\?\D:\Temp")]
    [InlineData(@"D:Temp")]
    [InlineData(@"D:\")]
    [InlineData(@"D:\This\..\Other")]
    [InlineData(@"D:\This\name.tmp:stream")]
    [InlineData(@"D:\This\NUL.txt")]
    [InlineData(@"D:\This\Trailing.")]
    public async Task AmbiguousAndVolumeRootsAreRejectedBeforeOpening(string root)
    {
        var result = await Scanner().ScanAsync(new ScanRequest(CleanMode.AiDev, [root]));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.InvalidRoot]);
        Assert.Equal(0, result.EntriesVisited);
    }

    [Fact]
    public async Task OverlappingAndRepeatedRootsDeduplicateObservedObjects()
    {
        TempFile(@"child\old.tmp");
        var scanner = Scanner();
        var one = await scanner.ScanAsync(General(Temp));
        var multiple = await scanner.ScanAsync(General(Path.Combine(Temp, "child"), Temp, Temp.ToLowerInvariant()));
        Assert.Equal(Assert.Single(one.Items).Identity, Assert.Single(multiple.Items).Identity);
        Assert.Equal(one.EntriesVisited, multiple.EntriesVisited);
        Assert.Equal(2, multiple.Omissions[SkipReason.DuplicateRoot]);
    }

    [Fact]
    public async Task RevalidationRejectsReplacementWithSameLengthAndLastWriteTime()
    {
        var file = TempFile("replace.tmp");
        var scanner = Scanner();
        var request = General(Temp);
        var item = Assert.Single((await scanner.ScanAsync(request)).Items);
        Assert.True((await scanner.RevalidateAsync(request, item)).IsCurrent);

        File.Move(file, file + ".held");
        TempFile("replace.tmp");
        var result = await scanner.RevalidateAsync(request, item);
        Assert.False(result.IsCurrent);
        Assert.Equal(SkipReason.SnapshotChanged, result.Reason);
    }

    [Fact]
    public async Task RevalidationRecomputesAgeAndSettings()
    {
        TempFile("old.tmp", Now.AddHours(-25));
        var clock = new TestClock(Now);
        var scanner = Scanner(clock);
        var request = General(Temp);
        var item = Assert.Single((await scanner.ScanAsync(request)).Items);
        clock.Now = Now.AddHours(-2);
        Assert.False((await scanner.RevalidateAsync(request, item)).IsCurrent);
        clock.Now = Now;
        var settings = ScanSettings.Parse("""{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
        var disabled = new ScanRequest(CleanMode.General, [Temp], settings);
        Assert.Equal(SkipReason.RuleDisabled, (await scanner.RevalidateAsync(disabled, item)).Reason);
    }

    [Fact]
    public async Task LockedItemIsReportedWithoutLosingItsUnlockedSibling()
    {
        var locked = TempFile("locked.tmp");
        var open = TempFile("open.tmp");
        using var blocker = File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Equal(open, Assert.Single(result.Items).FullPath, ignoreCase: true);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(1, result.Omissions[SkipReason.AccessDenied]);
    }

    [Fact]
    public async Task OldUnclassifiedFileIsNotATemporaryCandidate()
    {
        TempFile("original.cs");
        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.UnsupportedTemporaryName]);
    }

    [Fact]
    public async Task DirectoryChainIsPinnedDuringProgressAndReleasedAfterScan()
    {
        TempFile("a.tmp");
        var moved = Temp + "-moved";
        var checkedPin = false;
        var result = await Scanner().ScanAsync(General(Temp), progress: new InlineProgress(p =>
        {
            if (p.CandidatesFound != 1 || checkedPin)
                return;
            checkedPin = true;
            var failure = Assert.Throws<IOException>(() => Directory.Move(Temp, moved));
            Assert.Equal(32, failure.HResult & 0xFFFF);
        }));

        Assert.True(checkedPin);
        Assert.Equal("a.tmp", Assert.Single(result.Items).Name);
        Assert.Equal(ScanStatus.Complete, result.Status);
        Directory.Move(Temp, moved);
    }

    [Fact]
    public async Task ContinuesAfterFirstNativeDirectoryBatch()
    {
        for (var i = 0; i < 220; i++)
            TempFile($"{i:D4}-unclassified-with-a-long-filename.fixture");
        var last = TempFile("z-last.tmp");
        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(last, Assert.Single(result.Items).FullPath);
        Assert.Equal(221, result.EntriesVisited);
        Assert.Equal(220, result.Omissions[SkipReason.UnsupportedTemporaryName]);
    }

    [Theory]
    [InlineData(65, 17)] // Long components hit the 1,024-character path capacity first.
    [InlineData(1, 66)]  // Short components hit the depth cap first, during the nested .git probe.
    public async Task DiscoveredTraversalCutoffsArePartial(int width, int depth)
    {
        var branch = Temp;
        for (var i = 0; i < depth; i++)
            branch = Path.Combine(branch, new string('a', width));
        var unvisited = Path.Combine(branch, "unvisited.tmp");
        Write(unvisited, "fixture");
        File.SetLastWriteTimeUtc(unvisited, Now.AddHours(-25).UtcDateTime);
        var visible = TempFile("visible.tmp");

        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Equal(visible, Assert.Single(result.Items).FullPath);
        Assert.Equal(ScanStatus.Partial, result.Status);
        var only = Assert.Single(result.Omissions);
        Assert.Equal(SkipReason.TraversalCapacity, only.Key);
        Assert.Equal(1, only.Value);
    }

    [Theory]
    [InlineData(2, 20, SkipReason.EntryLimit)]
    [InlineData(20, 1, SkipReason.CandidateLimit)]
    public async Task PartialLimitsBoundWorkAndReportProgress(int entries, int candidates, SkipReason reason)
    {
        for (var i = 0; i < 6; i++)
            TempFile($"{i}.tmp");
        var observed = new List<ScanProgress>();
        var request = new ScanRequest(CleanMode.General, [Temp], limits: new(entries, candidates, TimeSpan.FromSeconds(10)));

        var result = await Scanner().ScanAsync(request, progress: new InlineProgress(observed.Add));
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(1, result.Omissions[reason]);
        Assert.InRange(result.EntriesVisited, 1, entries);
        Assert.InRange(result.Items.Length, 1, candidates);
        Assert.Equal(result.EntriesVisited, observed[^1].EntriesVisited);
        Assert.Equal(result.Items.Length, observed[^1].CandidatesFound);
    }

    [Fact]
    public async Task ElapsedLimitUsesMonotonicTime()
    {
        TempFile("old.tmp");
        var request = new ScanRequest(CleanMode.General, [Temp], limits: new(100, 100, TimeSpan.FromSeconds(1)));
        var result = await Scanner(new TestClock(Now, stepSeconds: 1)).ScanAsync(request);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(1, result.Omissions[SkipReason.ElapsedLimit]);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task CancellationWithdrawsObservationsAndTheOwnedReadClosesEnumerators()
    {
        TempFile("first.tmp");
        TempFile("second.tmp");
        using var stop = new CancellationTokenSource();

        var scanner = Scanner();
        var result = await scanner.ScanAsync(General(Temp), stop.Token,
            new InlineProgress(p => { if (p.CandidatesFound == 1) stop.Cancel(); }));
        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.Equal(1, result.Omissions[SkipReason.Cancelled]);
        Assert.Empty(result.Items);
        if (scanner.ActiveRead is { } draining)
            await draining.WaitAsync(TimeSpan.FromSeconds(5));
        Directory.Move(Temp, Temp + "-moved");
    }

    [Fact]
    public async Task PreCancelledDoesNotOpenAnyRoot()
    {
        var result = await Scanner().ScanAsync(General(Temp), new CancellationToken(canceled: true));
        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.Equal(0, result.EntriesVisited);
    }

    private sealed class InlineProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int DeviceIoControl(SafeFileHandle file, uint control, nint input, int inputSize,
        nint output, int outputSize, out int returned, nint overlapped);
}

using System.Reflection;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class IndependentScopeProvenance : Fixture
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EachAcceptedInstanceBelongsToTheRootThatAdmittedItNotTheMostSpecificPath()
    {
        var nestedItem = TempFile(@"branch\leaf\inside.tmp");
        var parentItem = TempFile(@"branch\beside.tmp");
        var separateItem = TempFile(@"separate\away.tmp");
        var leaf = Path.GetDirectoryName(nestedItem)!;
        var branch = Path.GetDirectoryName(parentItem)!;
        var separate = Path.GetDirectoryName(separateItem)!;
        var scanner = Scanner();
        using var scope = await Bind(scanner, leaf, separate, branch);

        var nestedOnly = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0]);
        var separateOnly = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [1]);
        var branchOnly = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [2]);
        var all = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0, 1, 2]);
        var rows = AssertComplete(all, 3);
        var branchKey = AssertComplete(branchOnly, 2)[nestedItem].Root;
        var separateKey = AssertComplete(separateOnly, 1)[separateItem].Root;
        var nestedKey = AssertComplete(nestedOnly, 1)[nestedItem].Root;
        Assert.NotSame(nestedKey, branchKey);
        Assert.NotSame(nestedKey, separateKey);
        Assert.NotSame(branchKey, separateKey);
        Assert.Same(branchKey, rows[nestedItem].Root);
        Assert.Same(branchKey, rows[parentItem].Root);
        Assert.Same(separateKey, rows[separateItem].Root);
        Assert.Equal(nestedOnly.Evidence[0].Item.Identity, rows[nestedItem].Item.Identity);
        Assert.NotSame(nestedOnly.Evidence[0].Item, rows[nestedItem].Item);
        Assert.Equal(1, all.Result.Scan!.Omissions[SkipReason.DuplicateRoot]);
        Assert.All(new[] { branchKey, separateKey, nestedKey },
            key => Assert.True(scanner.ScopeIssuedEvidenceRoot(scope, key)));
        Assert.False(scanner.ScopeIssuedEvidenceRoot(scope, new ScopedRootKey()));
        Assert.False(Scanner().ScopeIssuedEvidenceRoot(scope, branchKey));

        var refused = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [2, 2]);
        AssertUnavailable(refused, ScanScopeStatus.Refused);
    }

    [Fact]
    public async Task MismatchOnSecondActualRootDiscardsEvenEarlierAcceptedEvidence()
    {
        var firstPath = TempFile(@"a\first.tmp");
        var secondPath = TempFile(@"z\second.tmp");
        var first = Path.GetDirectoryName(firstPath)!;
        var second = Path.GetDirectoryName(secondPath)!;
        var firstIdentity = DirectoryIdentity(first);
        var secondIdentity = DirectoryIdentity(second);
        Assert.NotEqual(firstIdentity, secondIdentity);
        var opened = new List<FileIdentity>();
        var traversed = 0;
        var entryOpens = 0;
        var firstEntryOpens = 0;
        var rejectSecond = false;
        var scanner = WithProbe(new(stage =>
        {
            if (stage == ScopeReadStage.BeforeTraversal)
                traversed++;
            if (stage == ScopeReadStage.BeforeEntryOpen)
                entryOpens++;
        }, identity =>
        {
            opened.Add(identity);
            if (!rejectSecond && identity == secondIdentity)
                firstEntryOpens = entryOpens;
            return rejectSecond && identity == secondIdentity ? firstIdentity : identity;
        }));
        using var scope = await Bind(scanner, first, second);
        Assert.Equal(ScanScopeStatus.Success, await scanner.ValidateScopeAsync(scope));
        Assert.Empty(opened);
        var control = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0, 1]);
        AssertComplete(control, 2);
        Assert.Equal(new[] { firstIdentity, secondIdentity }, opened);
        opened.Clear();
        traversed = entryOpens = 0;
        rejectSecond = true; // Managed mismatch oracle; no file changes while native pins are held.
        AssertUnavailable(await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0, 1]),
            ScanScopeStatus.Stale);
        Assert.Equal(new[] { firstIdentity, secondIdentity }, opened);
        Assert.Equal(1, traversed);
        Assert.True(entryOpens > 0);
        Assert.Equal(firstEntryOpens, entryOpens);
        Assert.False(scanner.ScopeIssuedEvidenceRoot(scope, control.Evidence[0].Root));
    }

    [Fact]
    public async Task KeepingHistoricalEvidenceAliveCannotPinARetiredObjectOrRecognizeItsReplacement()
    {
        var original = TempFile(@"chosen\old.tmp");
        var replacement = TempFile(@"staged\old.tmp");
        var chosen = Path.GetDirectoryName(original)!;
        var staged = Path.GetDirectoryName(replacement)!;
        var previousDirectory = DirectoryIdentity(chosen);
        var scanner = Scanner();
        using var scope = await Bind(scanner, chosen);
        var old = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0]);
        var historical = AssertComplete(old, 1)[original];
        Assert.Empty(typeof(ScopedRootKey).GetFields(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static));
        scope.Dispose();
        Assert.False(scanner.ScopeIssuedEvidenceRoot(scope, historical.Root));
        Directory.Move(chosen, Path.Combine(Temp, "retired"));
        Directory.Move(staged, chosen);
        Assert.NotEqual(previousDirectory, DirectoryIdentity(chosen));
        using var rebound = await Bind(scanner, chosen);
        var current = AssertComplete(await scanner.ScanScopedWithEvidenceAsync(rebound, CleanMode.General, [0]), 1)[original];
        Assert.Equal(historical.Item.FullPath, current.Item.FullPath);
        Assert.NotEqual(historical.Item.Identity, current.Item.Identity);
        Assert.NotSame(historical.Root, current.Root);
        Assert.False(scanner.ScopeIssuedEvidenceRoot(rebound, historical.Root));
        Assert.Same(Assert.Single(old.Result.Scan!.Items), historical.Item);
        Assert.True(File.Exists(Path.Combine(Temp, "retired", "old.tmp")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationCheckpointWithholdsEvidenceAfterRetirementOrAbandonment(bool cancel)
    {
        TempFile("accepted.tmp");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var token = new CancellationTokenSource();
        var scanner = WithProbe(new(stage =>
        {
            if (stage == ScopeReadStage.BeforePublicationCheck)
            {
                entered.SetResult();
                Assert.True(release.Wait(Watchdog), "Publication checkpoint was not released.");
            }
        }));
        using var scope = await Bind(scanner, Temp);
        var progress = new List<ScanProgress>();
        var scan = scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0],
            cancellationToken: token.Token, progress: new InlineProgress(progress.Add));
        Task? draining = null;
        try
        {
            var first = await Task.WhenAny(entered.Task, scan).WaitAsync(Watchdog);
            var early = first == scan ? (await scan).Result.Status.ToString() : "not completed";
            Assert.True(first == entered.Task, $"Scan completed before publication checkpoint: {early}");
            draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.Contains(progress, p => p.EntriesVisited > 0);
            Assert.All(progress, p => Assert.Equal(0, p.CandidatesFound));
            if (cancel)
            {
                token.Cancel();
                AssertUnavailable(await scan.WaitAsync(Watchdog), ScanScopeStatus.Cancelled);
                Assert.False(draining.IsCompleted);
            }
            else
                scope.Dispose();
        }
        finally
        {
            release.Set();
            await scan.WaitAsync(Watchdog);
            if (draining is not null)
                await draining.WaitAsync(Watchdog);
        }
        AssertUnavailable(await scan, cancel ? ScanScopeStatus.Cancelled : ScanScopeStatus.Stale);
    }

    [Fact]
    public async Task PartialEmptyAndForeignReadsNeverReturnAmbientEvidence()
    {
        var first = TempFile(@"populated\a.tmp");
        TempFile(@"populated\b.tmp");
        var empty = Directory.CreateDirectory(Path.Combine(Temp, "empty")).FullName;
        var scanner = Scanner();
        using var scope = await Bind(scanner, Path.GetDirectoryName(first)!, empty);
        AssertComplete(await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0]), 2);
        var partial = await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0],
            limits: new ScanLimits(1, 100, Watchdog));
        Assert.Equal(ScanScopeStatus.Success, partial.Result.Status);
        Assert.Equal(ScanStatus.Partial, partial.Result.Scan!.Status);
        Assert.Single(partial.Result.Scan.Items);
        Assert.Empty(partial.Evidence);
        AssertComplete(await scanner.ScanScopedWithEvidenceAsync(scope, CleanMode.General, [1]), 0);
        AssertUnavailable(await Scanner().ScanScopedWithEvidenceAsync(scope, CleanMode.General, [0]),
            ScanScopeStatus.Stale);
    }

    private WindowsScanner WithProbe(ScopeReadProbe probe) =>
        new(new ScanProtectionContext(Temp, []), new TestClock(Now), probe);

    private static async Task<WindowsScanScope> Bind(WindowsScanner scanner, params string[] paths)
    {
        var result = await scanner.BindScopeAsync(paths.Select(path => new ScanScopeSelection(path, [CleanMode.General])).ToArray());
        Assert.Equal(ScanScopeStatus.Success, result.Status);
        return Assert.IsAssignableFrom<WindowsScanScope>(result.Scope);
    }

    private static FileIdentity DirectoryIdentity(string path)
    {
        Assert.True(ScanPath.TryParse(path, allowVolume: false, out var parsed));
        using var chain = NodeChain.Open(parsed, Native.ResolveVolume(parsed.Drive), static () => { });
        return chain.Leaf.Identity;
    }

    private static Dictionary<string, ScopedCandidateEvidence> AssertComplete(ScopedScanEvidenceResult result, int count)
    {
        Assert.Equal(ScanScopeStatus.Success, result.Result.Status);
        var scan = Assert.IsType<ScanResult>(result.Result.Scan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Assert.Equal(count, scan.Items.Length);
        Assert.Equal(count, result.Evidence.Length);
        for (var index = 0; index < count; index++)
            Assert.Same(scan.Items[index], result.Evidence[index].Item);
        return result.Evidence.ToDictionary(entry => entry.Item.FullPath);
    }

    private static void AssertUnavailable(ScopedScanEvidenceResult result, ScanScopeStatus status)
    {
        Assert.Equal(status, result.Result.Status);
        Assert.Null(result.Result.Scan);
        Assert.Empty(result.Evidence);
    }

    private sealed class InlineProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }
}

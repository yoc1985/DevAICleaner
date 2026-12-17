using DevAICleaner.Core;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.ManualSelection;

[Collection(nameof(ProjectFolderGitEvidenceTests))]
public sealed class ManualProjectFileRecycleTests
{
    private const string LeafName = "untracked.data";

    [Fact]
    public async Task UnchangedProofOwnsOneExactHandoffAndCannotBeReplayed()
    {
        using var lifetime = new CancellationTokenSource();
        var fixture = await Setup();
        var before = ReadOriginal(fixture.Path);
        Assert.Equal(fixture.Proof.File.Metadata.Identity, before.Identity);
        var review = await Prepare(fixture, lifetime.Token);
        var synthetic = new SyntheticRecycle(approve =>
        {
            var admitted = approve();
            approve();
            return admitted ? RecycleStatus.Recycled : RecycleStatus.AdmissionRefused;
        });

        var result = await fixture.Scanner.RecycleProjectFileAsync(review, synthetic.Confirm,
            synthetic.Dispatch, default, synthetic.Send);

        Assert.Equal(fixture.Path, review.FullPath);
        Assert.Equal(fixture.Path, result.Path);
        Assert.Equal(ManualRecycleStatus.Recycled, result.Status);
        Assert.False(result.StopsBatch);
        Assert.Same(review, Assert.Single(synthetic.Presentations));
        Assert.Equal(fixture.Path, Assert.Single(synthetic.Handoffs));
        Assert.Equal(1, synthetic.Dispatches);
        Assert.Equal(new[] { true, false }, synthetic.Admissions);
        Assert.False(synthetic.Callback!());
        await AssertNoReplay(fixture.Scanner, review);
        Assert.Null(await fixture.Scanner.PrepareProjectFileRecycleAsync(fixture.Proof, ScanSettings.Default, lifetime.Token));
        Assert.Null((await fixture.Scanner.CheckManualFileAsync(fixture.Scan, fixture.Path, ScanSettings.Default)).Evidence);
        AssertOriginal(before, fixture.Path);
    }

    [Theory]
    [InlineData("stage-2")]
    [InlineData("head")]
    [InlineData("unrelated-index")]
    public async Task GitDriftDuringConsentBlocksTransportWithoutChangingTheLeaf(string change)
    {
        using var lifetime = new CancellationTokenSource();
        var fixture = await Setup();
        var before = ReadOriginal(fixture.Path);
        var review = await Prepare(fixture, lifetime.Token);
        var synthetic = new SyntheticRecycle();

        var result = await fixture.Scanner.RecycleProjectFileAsync(review, presented =>
        {
            var entry = new ProjectFolderGitEvidenceTests.Entry(LeafName, fixture.Oid);
            if (change == "head")
                fixture.Git.WriteHead(entry);
            else
                fixture.Git.WriteIndex(change == "stage-2"
                    ? entry with { Stage = 2 }
                    : entry with { Name = "unrelated.data" });
            return synthetic.Confirm(presented);
        }, synthetic.Dispatch, default, synthetic.Send);

        Assert.Same(review, Assert.Single(synthetic.Presentations));
        synthetic.AssertNoTransport();
        Assert.Equal(fixture.Path, result.Path);
        Assert.Equal(ManualRecycleStatus.Rejected, result.Status);
        Assert.Equal(SkipReason.GitUnverified, result.Detail);
        AssertOriginal(before, fixture.Path);
        var current = await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan, fixture.Path, ScanSettings.Default);
        if (change == "unrelated-index")
        {
            var revised = Assert.IsType<ManualFileGitObservation>(current);
            Assert.NotEqual(fixture.Proof.Git.MetadataDigest, revised.Git.MetadataDigest);
            Assert.Equal(fixture.Proof.File.Metadata, revised.File.Metadata);
        }
        else
            Assert.Null(current);
        await AssertNoReplay(fixture.Scanner, review);
    }

    [Theory]
    [InlineData("stage-2")]
    [InlineData("policy")]
    [InlineData("revoke")]
    [InlineData("cancel")]
    [InlineData("dispatcher-error")]
    public async Task LastNativeCheckRunsAfterTheWaitingDispatcherTurn(string change)
    {
        using var lifetime = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        var fixture = await Setup();
        var before = ReadOriginal(fixture.Path);
        var review = await Prepare(fixture, lifetime.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(10);
        var synthetic = new SyntheticRecycle(approve => approve()
            ? RecycleStatus.Recycled : RecycleStatus.AdmissionRefused);
        var pending = fixture.Scanner.RecycleProjectFileAsync(review, synthetic.Confirm, turn =>
        {
            synthetic.Dispatch(turn);
            // Even after the authority action ran, the synchronous dispatcher call need
            // not have returned yet. An earlier proof must not authorize this handoff.
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
            if (change == "dispatcher-error")
                throw new InvalidOperationException("Synthetic failure after the authority turn.");
        }, cancel.Token, synthetic.Send);

        try
        {
            var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
            if (first == pending)
                Assert.Fail($"Recycle completed before the dispatcher checkpoint: {await pending}");
            switch (change)
            {
                case "stage-2":
                    fixture.Git.WriteIndex(new ProjectFolderGitEvidenceTests.Entry(LeafName, fixture.Oid, Stage: 2));
                    break;
                case "policy":
                    var store = new DetectionCatalogStore(Path.Combine(fixture.Git.FixtureRoot, "Preferences"));
                    var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
                    Assert.NotNull(store.Save(catalog, catalog.Catalog.WithAdditionalProtectedPaths([fixture.Path])).Snapshot);
                    break;
                case "revoke":
                    Assert.Equal(ApprovedRootStatus.Ready, fixture.Registry.Revoke(fixture.Snapshot,
                        Assert.Single(fixture.Snapshot.Rows), ScanSettings.Default).Status);
                    break;
                case "cancel":
                    cancel.Cancel();
                    break;
            }
        }
        finally
        {
            release.SetResult();
            await pending;
        }

        var result = await pending;
        Assert.Equal(fixture.Path, result.Path);
        var (status, reason, detail) = change switch
        {
            "stage-2" => (ManualRecycleStatus.Rejected, ManualPermanentReason.Protected, (SkipReason?)SkipReason.GitUnverified),
            "policy" => (ManualRecycleStatus.Rejected, ManualPermanentReason.PolicyChanged, SkipReason.ProtectionUnavailable),
            "revoke" => (ManualRecycleStatus.Rejected, ManualPermanentReason.Ineligible, SkipReason.InvalidRoot),
            "cancel" => (ManualRecycleStatus.CancelledOriginalVerified, ManualPermanentReason.Cancelled, null),
            _ => (ManualRecycleStatus.NotProcessed, ManualPermanentReason.CommitRefused, null)
        };
        Assert.Equal(status, result.Status);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(detail, result.Detail);
        Assert.Same(review, Assert.Single(synthetic.Presentations));
        Assert.Equal(fixture.Path, Assert.Single(synthetic.Handoffs));
        Assert.Equal(1, synthetic.Dispatches);
        Assert.False(Assert.Single(synthetic.Admissions));
        AssertOriginal(before, fixture.Path);
        await AssertNoReplay(fixture.Scanner, review);
    }

    [Theory]
    [InlineData("foreign-owner")]
    [InlineData("retired-generation")]
    [InlineData("declined")]
    public async Task StaleAuthorityOrDeclinedConsentNeverReachesTransport(string condition)
    {
        using var generation = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        var fixture = await Setup(generation.Token);
        var before = ReadOriginal(fixture.Path);
        var review = await Prepare(fixture, lifetime.Token);
        var receiver = condition == "foreign-owner" ? new WindowsScanner(fixture.Host) : fixture.Scanner;
        if (condition == "retired-generation")
            generation.Cancel();
        var synthetic = new SyntheticRecycle();

        var result = await receiver.RecycleProjectFileAsync(review, presented =>
        {
            synthetic.Confirm(presented);
            return condition != "declined";
        }, synthetic.Dispatch, default, synthetic.Send);

        if (condition == "declined")
            Assert.Same(review, Assert.Single(synthetic.Presentations));
        else
            Assert.Empty(synthetic.Presentations);
        Assert.Equal(fixture.Path, result.Path);
        Assert.Equal(ManualRecycleStatus.NotProcessed, result.Status);
        Assert.Equal(condition == "declined" ? ManualPermanentReason.CommitRefused : ManualPermanentReason.InvalidObservation,
            result.Reason);
        synthetic.AssertNoTransport();
        AssertOriginal(before, fixture.Path);
        await AssertNoReplay(receiver, review);
    }

    [Theory]
    [InlineData(nameof(RecycleStatus.Refused), false, nameof(ManualRecycleStatus.RefusedOriginalVerified), false)]
    [InlineData(nameof(RecycleStatus.Refused), true, nameof(ManualRecycleStatus.Indeterminate), true)]
    [InlineData(nameof(RecycleStatus.Uncertain), true, nameof(ManualRecycleStatus.Indeterminate), true)]
    [InlineData(nameof(RecycleStatus.Recycled), false, nameof(ManualRecycleStatus.Indeterminate), true)]
    public async Task SettlementDoesNotInventAReceiptOrRetry(string receipt, bool callApprove, string status, bool stops)
    {
        using var lifetime = new CancellationTokenSource();
        var fixture = await Setup();
        var before = ReadOriginal(fixture.Path);
        var review = await Prepare(fixture, lifetime.Token);
        var synthetic = new SyntheticRecycle(approve =>
        {
            if (callApprove)
                approve();
            return Enum.Parse<RecycleStatus>(receipt);
        });

        var result = await fixture.Scanner.RecycleProjectFileAsync(review, synthetic.Confirm, synthetic.Dispatch,
            default, synthetic.Send);

        Assert.Equal(fixture.Path, result.Path);
        Assert.Equal(status, result.Status.ToString());
        Assert.Equal(stops, result.StopsBatch);
        Assert.Same(review, Assert.Single(synthetic.Presentations));
        Assert.Equal(fixture.Path, Assert.Single(synthetic.Handoffs));
        Assert.Equal(callApprove ? 1 : 0, synthetic.Dispatches);
        if (callApprove)
            Assert.True(Assert.Single(synthetic.Admissions));
        else
            Assert.Empty(synthetic.Admissions);
        Assert.False(synthetic.Callback!()); // A callback that arrives after settlement has no authority.
        Assert.Equal(callApprove ? 1 : 0, synthetic.Dispatches);
        AssertOriginal(before, fixture.Path);
        await AssertNoReplay(fixture.Scanner, review);
    }

    private static async Task AssertNoReplay(WindowsScanner scanner, ProjectFileRecycleReview review)
    {
        var replay = new SyntheticRecycle();
        var result = await scanner.RecycleProjectFileAsync(review, replay.Confirm, replay.Dispatch, default, replay.Send);
        Assert.Equal(review.FullPath, result.Path);
        Assert.Equal(ManualRecycleStatus.NotProcessed, result.Status);
        Assert.Empty(replay.Presentations);
        replay.AssertNoTransport();
    }

    private static async Task<ProjectFileRecycleReview> Prepare(TestFixture fixture, CancellationToken lifetime) =>
        Assert.IsType<ProjectFileRecycleReview>(await fixture.Scanner.PrepareProjectFileRecycleAsync(
            fixture.Proof, ScanSettings.Default, lifetime));

    private static (FileIdentity Identity, FileStamp Stamp, byte[] Bytes) ReadOriginal(string path)
    {
        Assert.True(ScanPath.TryParse(path, allowVolume: false, out var parsed));
        using var chain = NodeChain.Open(parsed, Native.ResolveVolume(parsed.Drive), static () => { });
        Assert.Equal(path, chain.Leaf.FullPath);
        return (chain.Leaf.Identity, chain.Leaf.Initial, File.ReadAllBytes(path));
    }

    private static void AssertOriginal((FileIdentity Identity, FileStamp Stamp, byte[] Bytes) before, string path)
    {
        var after = ReadOriginal(path);
        Assert.Equal(before.Identity, after.Identity);
        Assert.Equal(before.Stamp, after.Stamp);
        Assert.Equal(before.Bytes, after.Bytes);
    }

    private static async Task<TestFixture> Setup(CancellationToken generation = default)
    {
        var git = new ProjectFolderGitEvidenceTests();
        var oid = git.Initialize("Project");
        var project = Path.Combine(git.FixtureRoot, "Project");
        Directory.Move(Path.Combine(git.FixtureRoot, ".git"), Path.Combine(project, ".git"));
        git.GitRoot = project;
        var preferences = Path.Combine(git.FixtureRoot, "Preferences");
        var host = new ScanProtectionContext(git.FixtureTemp, [], Path.Combine(preferences, "settings.json"));
        var scanner = new WindowsScanner(host);
        var registry = new ApprovedRootRegistry(preferences, host);
        var empty = registry.Open(ScanSettings.Default).Snapshot!;
        var saved = registry.Approve(empty, project, ScanSettings.Default).Snapshot!;
        var selection = registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default)!;
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]));
        var scan = await scanner.ScanApprovedRootManualAsync(preparation.Plan!, registry, selection, generation);
        Assert.True(scan.Status == ScanStatus.Complete, string.Join(", ", scan.Omissions.Select(x => $"{x.Key}: {x.Value}")));
        var path = Path.Combine(project, LeafName);
        File.WriteAllText(path, "synthetic");
        var proof = Assert.IsType<ManualFileGitObservation>(
            await scanner.ObserveManualFileGitAsync(scan, path, ScanSettings.Default));
        return new(git, oid, path, host, scanner, scan, registry, saved, proof);
    }

    private sealed record TestFixture(ProjectFolderGitEvidenceTests Git, string Oid, string Path,
        ScanProtectionContext Host, WindowsScanner Scanner, ScanResult Scan, ApprovedRootRegistry Registry,
        ApprovedRootSnapshot Snapshot, ManualFileGitObservation Proof);

    // No Shell, filesystem mutation or cleanup. Only the exact native admission callback and a synthetic receipt.
    private sealed class SyntheticRecycle(Func<Func<bool>, RecycleStatus>? reply = null)
    {
        internal List<ProjectFileRecycleReview> Presentations { get; } = [];
        internal List<string> Handoffs { get; } = [];
        internal List<bool> Admissions { get; } = [];
        internal int Dispatches { get; private set; }
        internal Func<bool>? Callback { get; private set; }

        internal bool Confirm(ProjectFileRecycleReview review)
        {
            Presentations.Add(review);
            return true;
        }

        internal void Dispatch(Action turn)
        {
            Dispatches++;
            turn();
        }

        internal Task<RecycleResult> Send(string path, Func<bool> approve, CancellationToken _)
        {
            Handoffs.Add(path);
            Callback = approve;
            var status = reply?.Invoke(() =>
            {
                var accepted = approve();
                Admissions.Add(accepted);
                return accepted;
            }) ?? RecycleStatus.Uncertain;
            return Task.FromResult(new RecycleResult(status, "Synthetic settlement."));
        }

        internal void AssertNoTransport()
        {
            Assert.Empty(Handoffs);
            Assert.Empty(Admissions);
            Assert.Equal(0, Dispatches);
        }
    }
}

using DevAICleaner.Core;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;
using System.Security.Cryptography;

namespace DevAICleaner.Scan.Tests.ManualSelection;

[Collection(nameof(ProjectFolderGitEvidenceTests))]
public sealed class ManualFileGitEvidenceTests
{
    [Fact]
    public async Task UntrackedDirectChildHasBoundObservation()
    {
        var fixture = await Setup();
        var before = Inventory(fixture.Project);
        var proof = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.Same(fixture.Scan, proof.File.Observation);
        Assert.Same(fixture.Selection, proof.File.Source);
        Assert.Equal(fixture.File, proof.File.FullPath);
        Assert.Equal(proof.File.Metadata.Identity, proof.Git.Candidate);
        Assert.Equal(proof.Git.Project, proof.Git.Worktree);
        Assert.Equal("untracked.data", proof.Git.RepositoryRelativePath);
        var repeat = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.Equal(proof.Git, repeat.Git);
        Assert.Equal(proof.File.Metadata, repeat.File.Metadata);
        Assert.Equal(before, Inventory(fixture.Project));
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
        Assert.Null((await fixture.Scanner.CheckManualFileAsync(fixture.Scan, fixture.File, ScanSettings.Default)).Evidence);
    }

    [Theory]
    [InlineData("head", 0)]
    [InlineData("index", 0)]
    [InlineData("index", 1)]
    [InlineData("index", 2)]
    [InlineData("index", 3)]
    public async Task TrackedHeadOrAnyIndexStageRefuses(string source, int stage)
    {
        var fixture = await Setup();
        Assert.NotNull(await fixture.Observe());
        var entry = new ProjectFolderGitEvidenceTests.Entry("untracked.data", fixture.Oid, Stage: stage);
        if (source == "head")
            fixture.Git.WriteHead(entry);
        else
            fixture.Git.WriteIndex(entry);
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("pointer")]
    [InlineData("packed")]
    [InlineData("lock")]
    public async Task MissingOrUnsupportedRepositoryRefuses(string variant)
    {
        var fixture = await Setup();
        Assert.NotNull(await fixture.Observe());
        var git = Path.Combine(fixture.Project, ".git");
        if (variant is "absent" or "pointer")
        {
            Directory.Move(git, Path.Combine(fixture.Git.FixtureRoot, "saved-git"));
            if (variant == "pointer")
                File.WriteAllText(git, "gitdir: ../elsewhere");
        }
        else if (variant == "packed")
            File.WriteAllText(Path.Combine(git, "objects", "pack", "fixture.pack"), "fixture");
        else
            File.WriteAllText(Path.Combine(git, "index.lock"), "");
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task ChangedGitRevisionAndLeafIdentityAreNotReused()
    {
        var fixture = await Setup();
        var first = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        fixture.Git.WriteIndex(new ProjectFolderGitEvidenceTests.Entry("another.data", fixture.Oid));
        var second = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.NotEqual(first.Git.MetadataDigest, second.Git.MetadataDigest);
        File.Move(fixture.File, Path.Combine(fixture.Project, "original.data"));
        File.WriteAllText(fixture.File, "synthetic");
        var third = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.NotEqual(second.File.Metadata.Identity, third.File.Metadata.Identity);
        Assert.Equal(third.File.Metadata.Identity, third.Git.Candidate);
    }

    [Fact]
    public async Task StaleOwnerAndCancelledGenerationRefuse()
    {
        using var generation = new CancellationTokenSource();
        var fixture = await Setup(generation: generation.Token);
        Assert.NotNull(await fixture.Observe());
        Assert.Null(await new WindowsScanner(fixture.Host).ObserveManualFileGitAsync(fixture.Scan, fixture.File, ScanSettings.Default));
        generation.Cancel();
        Assert.Null(await fixture.Observe());
    }

    [Fact]
    public async Task ProtectedOrNonDirectTargetsAndPolicyChangesRefuse()
    {
        var fixture = await Setup();
        Assert.NotNull(await fixture.Observe());
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan, fixture.Project, ScanSettings.Default));
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan,
            Path.Combine(fixture.Project, ".git", "HEAD"), ScanSettings.Default));
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan, fixture.File,
            ScanSettings.FromRestrictions([], [fixture.File])));
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("stream")]
    [InlineData("directory")]
    [InlineData("protected")]
    public async Task ExistingImmutableLeafProtectionsStillRefuse(string kind)
    {
        var fixture = await Setup();
        var target = fixture.File;
        if (kind == "hidden")
            File.SetAttributes(target, FileAttributes.Hidden);
        else if (kind == "stream")
            File.WriteAllText(target + ":extra", "synthetic");
        else if (kind == "directory")
        {
            target = Path.Combine(fixture.Project, "folder");
            Directory.CreateDirectory(target);
        }
        else
        {
            target = Path.Combine(fixture.Project, ".env.local");
            File.WriteAllText(target, "synthetic");
        }
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan, target, ScanSettings.Default));
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task ChangedRepositoryBetweenPassesRefuses()
    {
        Action? mutate = null;
        var fixture = await Setup(beforeFinal: () => mutate?.Invoke());
        mutate = () => fixture.Git.WriteIndex(new ProjectFolderGitEvidenceTests.Entry("untracked.data", fixture.Oid));
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task HeldLeafCannotBeReplacedDuringObservation()
    {
        Action? attempt = null;
        var fixture = await Setup(beforeFinal: () => attempt?.Invoke());
        attempt = () => Assert.Throws<IOException>(() =>
            File.Move(fixture.File, Path.Combine(fixture.Project, "moved.data")));
        var observed = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.Equal(observed.File.Metadata.Identity, observed.Git.Candidate);
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task RevocationBetweenPassesRefuses()
    {
        Action? revoke = null;
        var fixture = await Setup(beforeFinal: () => revoke?.Invoke());
        revoke = () => Assert.Equal(ApprovedRootStatus.Ready,
            fixture.Registry.Revoke(fixture.Snapshot, Assert.Single(fixture.Snapshot.Rows), ScanSettings.Default).Status);
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Theory]
    [InlineData("head")]
    [InlineData("index")]
    public async Task CaseAliasedTrackedFileRefusesWithoutMutation(string kind)
    {
        var fixture = await Setup();
        var entry = new ProjectFolderGitEvidenceTests.Entry("UNTRACKED.DATA", fixture.Oid, Stage: 0);
        if (kind == "head") fixture.Git.WriteHead(entry); else fixture.Git.WriteIndex(entry);
        var before = Inventory(fixture.Project);
        Assert.Null(await fixture.Observe());
        Assert.Equal(before, Inventory(fixture.Project));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TrackedIndexStagesRefuseWithoutMutation(int stage)
    {
        var fixture = await Setup();
        fixture.Git.WriteIndex(new ProjectFolderGitEvidenceTests.Entry("untracked.data", fixture.Oid, Stage: stage));
        var before = Inventory(fixture.Project);
        Assert.Null(await fixture.Observe());
        Assert.Equal(before, Inventory(fixture.Project));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("pointer")]
    [InlineData("packed")]
    public async Task InconclusiveRepositoryRefusesWithoutMutation(string variant)
    {
        var fixture = await Setup();
        var git = Path.Combine(fixture.Project, ".git");
        if (variant == "packed")
            File.WriteAllText(Path.Combine(git, "objects", "pack", "unsupported.pack"), "synthetic");
        else
        {
            Directory.Move(git, Path.Combine(fixture.Git.FixtureRoot, "saved-git"));
            if (variant == "pointer") File.WriteAllText(git, "gitdir: ../saved-git");
        }
        var before = Inventory(fixture.Project);
        Assert.Null(await fixture.Observe());
        Assert.Equal(before, Inventory(fixture.Project));
    }

    [Fact]
    public async Task OutsidePathAndNewIndexLockRefuse()
    {
        Action? mutate = null;
        var fixture = await Setup(beforeFinal: () => mutate?.Invoke());
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan,
            Path.Combine(fixture.Project, "..", "outside.data"), ScanSettings.Default));
        mutate = () => File.WriteAllText(Path.Combine(fixture.Project, ".git", "index.lock"), "");
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task CaseMismatchedRequestedPathRefuses()
    {
        var fixture = await Setup();
        Assert.NotNull(await fixture.Observe());
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan,
            Path.Combine(fixture.Project, "UNTRACKED.DATA"), ScanSettings.Default));
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task AmbiguousAncestorMarkerRefuses()
    {
        var fixture = await Setup();
        Assert.NotNull(await fixture.Observe());
        File.WriteAllText(Path.Combine(fixture.Git.FixtureRoot, ".git"), "gitdir: elsewhere");
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task ChangedUnrelatedPolicyRefusesAndObservationIsNotActionAuthority()
    {
        var fixture = await Setup();
        var before = Inventory(fixture.Project);
        var proof = Assert.IsType<ManualFileGitObservation>(await fixture.Observe());
        Assert.False(typeof(ManualFileGitObservation).IsPublic);
        Assert.False(typeof(CleanItem).IsAssignableFrom(proof.GetType()));
        Assert.Equal(new[] { "File", "Git" }, typeof(ManualFileGitObservation).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        var unrelated = Path.Combine(fixture.Project, "elsewhere.data");
        Assert.Null(await fixture.Scanner.ObserveManualFileGitAsync(fixture.Scan, fixture.File, ScanSettings.FromRestrictions([], [unrelated])));
        var store = new DetectionCatalogStore(Path.Combine(fixture.Git.FixtureRoot, "Preferences"));
        var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.NotNull(store.Save(catalog, catalog.Catalog.WithAdditionalProtectedPaths([unrelated])).Snapshot);
        Assert.Null(await fixture.Observe());
        Assert.Equal(before, Inventory(fixture.Project));
    }

    [Fact]
    public async Task CancellationAtFinalChecksRefusesWithoutMutation()
    {
        using var cts = new CancellationTokenSource();
        var fixture = await Setup(generation: cts.Token, beforeFinal: () => cts.Cancel());
        var before = Inventory(fixture.Project);
        Assert.Null(await fixture.Observe());
        Assert.Equal(before, Inventory(fixture.Project));
    }

    [Fact]
    public async Task UnrelatedIndexRevisionBetweenPassesRefuses()
    {
        Action? change = null;
        var fixture = await Setup(beforeFinal: () => change?.Invoke());
        change = () => fixture.Git.WriteIndex(new ProjectFolderGitEvidenceTests.Entry("unrelated.data", fixture.Oid));
        Assert.Null(await fixture.Observe());
        Assert.Equal("synthetic", File.ReadAllText(fixture.File));
    }

    [Fact]
    public async Task RepositoryAboveApprovedNestedRootProducesIncompleteScan()
    {
        var git = new ProjectFolderGitEvidenceTests();
        git.Initialize("Project");
        var project = Path.Combine(git.FixtureRoot, "Project");
        var preferences = Path.Combine(git.FixtureRoot, "Preferences");
        var host = new ScanProtectionContext(git.FixtureTemp, [], Path.Combine(preferences, "settings.json"));
        var scanner = new WindowsScanner(host);
        var registry = new ApprovedRootRegistry(preferences, host);
        var empty = registry.Open(ScanSettings.Default).Snapshot!;
        var saved = registry.Approve(empty, project, ScanSettings.Default).Snapshot!;
        var selection = registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default)!;
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]));
        var scan = await scanner.ScanApprovedRootManualAsync(preparation.Plan!, registry, selection);
        var file = Path.Combine(project, "untracked.data");
        File.WriteAllText(file, "synthetic");
        Assert.NotEqual(ScanStatus.Complete, scan.Status);
        Assert.Null(await scanner.ObserveManualFileGitAsync(scan, file, ScanSettings.Default));
        Assert.Equal("synthetic", File.ReadAllText(file));
    }

    private static string[] Inventory(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => $"{Path.GetRelativePath(root, path)}|{File.GetLastWriteTimeUtc(path).Ticks}|" +
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();

    private static async Task<TestFixture> Setup(CancellationToken generation = default, Action? beforeFinal = null)
    {
        var git = new ProjectFolderGitEvidenceTests();
        var oid = git.Initialize("Project");
        var project = Path.Combine(git.FixtureRoot, "Project");
        Directory.Move(Path.Combine(git.FixtureRoot, ".git"), Path.Combine(project, ".git"));
        git.GitRoot = project;
        var file = Path.Combine(project, "untracked.data");
        var preferences = Path.Combine(git.FixtureRoot, "Preferences");
        var host = new ScanProtectionContext(git.FixtureTemp, [], Path.Combine(preferences, "settings.json"));
        var scanner = new WindowsScanner(host) { BeforeManualFileFinalChecks = beforeFinal };
        var registry = new ApprovedRootRegistry(preferences, host);
        var empty = registry.Open(ScanSettings.Default).Snapshot!;
        var saved = registry.Approve(empty, project, ScanSettings.Default).Snapshot!;
        var selection = registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default)!;
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]));
        var scan = await scanner.ScanApprovedRootManualAsync(preparation.Plan!, registry, selection, generation);
        Assert.True(scan.Status == ScanStatus.Complete, string.Join(", ", scan.Omissions.Select(x => $"{x.Key}: {x.Value}")));
        File.WriteAllText(file, "synthetic");
        return new(git, oid, project, file, host, scanner, scan, selection, registry, saved);
    }

    private sealed record TestFixture(ProjectFolderGitEvidenceTests Git, string Oid, string Project, string File,
        ScanProtectionContext Host, WindowsScanner Scanner, ScanResult Scan, ApprovedRootSelection Selection,
        ApprovedRootRegistry Registry, ApprovedRootSnapshot Snapshot)
    {
        internal Task<ManualFileGitObservation?> Observe() => Scanner.ObserveManualFileGitAsync(Scan, File, ScanSettings.Default);
    }
}

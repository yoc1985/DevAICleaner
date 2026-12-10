using System.Security.Cryptography;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("obj")]
    [InlineData("bin")]
    public async Task ProjectFolderPermanentTests_RemovesAndRegeneratesOnlyReviewedTree(string kind)
    {
        var fixture = await PreparePermanentFolder(kind);
        using var lifetime = new CancellationTokenSource();
        var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, fixture.Reviewed,
            static admit => admit(), static () => true, lifetime.Token);

        Assert.True(result.Status == ProjectFolderPermanentStatus.Deleted, result.ToString());
        Assert.Equal(fixture.Reviewed.Tree.Entries.Length, result.ConfirmedRemoved);
        Assert.Equal(ManualPermanentReason.None, result.Reason);
        Assert.False(Path.Exists(fixture.Target));
        Assert.Equal(fixture.ProjectBefore, TreeOutsidePermanentTarget(fixture.Target));

        if (kind == "obj")
            await RestoreOffline(fixture.Project);
        else
        {
            await BuildLibrary(fixture.Project, "Debug");
            await BuildLibrary(fixture.Project, "Release");
        }
        Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
        Assert.Equal(fixture.ProjectBefore, TreeOutsidePermanentTarget(fixture.Target));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("protected")]
    [InlineData("replacement")]
    [InlineData("locked")]
    [InlineData("directory-stream")]
    [InlineData("nested-git")]
    [InlineData("settings")]
    [InlineData("cancelled")]
    [InlineData("refused")]
    [InlineData("copied-review")]
    public async Task ProjectFolderPermanentTests_RefusesBeforeAnyDisposition(string change)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var reviewed = fixture.Reviewed;
        var gateInvoked = 0;
        Action? delayedCommit = null;
        switch (change)
        {
            case "unknown": Write(Path.Combine(fixture.Target, "owned-notes.txt"), "Keep these notes."); break;
            case "protected": Write(Path.Combine(fixture.Target, "credentials", "keep.txt"), "Synthetic protected content."); break;
            case "replacement":
                var previous = fixture.Target + "-previous";
                Directory.Move(fixture.Target, previous);
                Directory.CreateDirectory(fixture.Target);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(fixture.Target, Path.GetFileName(file)));
                Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
                break;
            case "settings": Write(fixture.Settings, """{"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}"""); break;
            case "directory-stream": File.WriteAllText(fixture.Target + ":fixture", "Synthetic stream; keep intact."); break;
            case "nested-git": Write(Path.Combine(fixture.Target, ".git", "HEAD"), "ref: refs/heads/main\n"); break;
            case "cancelled": lifetime.Cancel(); break;
            case "copied-review": reviewed = reviewed with { }; break;
        }
        var before = Tree(Root);
        using (change == "locked" ? new FileStream(Path.Combine(fixture.Target, AssetsName), FileMode.Open,
            FileAccess.Read, FileShare.Read) : null)
        {
            var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, reviewed, admit =>
            {
                gateInvoked++;
                if (change == "refused")
                    delayedCommit = admit;
                else
                    admit();
            }, static () => true, lifetime.Token);
            Assert.Equal(ProjectFolderPermanentStatus.Refused, result.Status);
            Assert.Equal(0, result.ConfirmedRemoved);
            if (change == "locked")
                Assert.Equal(ManualPermanentReason.Contended, result.Reason);
            if (change == "cancelled")
                Assert.Equal(ManualPermanentReason.Cancelled, result.Reason);
            if (change == "copied-review")
                Assert.Equal(ManualPermanentReason.InvalidObservation, result.Reason);
            if (change == "refused")
            {
                Assert.Equal(ManualPermanentReason.CommitRefused, result.Reason);
                Assert.Equal(1, gateInvoked);
                Assert.NotNull(delayedCommit);
                delayedCommit();
                var replay = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, reviewed,
                    static admit => admit(), static () => true, lifetime.Token);
                Assert.Equal(ManualPermanentReason.InvalidObservation, replay.Reason);
            }
        }
        Assert.Equal(before, Tree(Root));
        if (change == "directory-stream")
            Assert.Equal("Synthetic stream; keep intact.", File.ReadAllText(fixture.Target + ":fixture"));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("HEAD")]
    public async Task ProjectFolderPermanentTests_RechecksGitAfterEnteringTheFirstAuthorityTurn(string source)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var git = Path.Combine(Path.GetDirectoryName(fixture.Project)!, ".git");
        var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, fixture.Reviewed, admit =>
        {
            if (source == "index")
            {
                // A normal update lock means the index cannot be verified right now.
                Write(Path.Combine(git, "index.lock"), "Owned synthetic pending update.");
            }
            else
            {
                var blob = StoreAdmissionObject(git, "blob", "Owned notes."u8);
                var obj = StoreAdmissionObject(git, "tree", [.. "100644 notes.txt\0"u8, .. Convert.FromHexString(blob)]);
                var tree = StoreAdmissionObject(git, "tree", [.. "40000 obj\0"u8, .. Convert.FromHexString(obj)]);
                Write(Path.Combine(git, "refs", "heads", "main"), StoreAdmissionCommit(git, tree) + "\n");
            }
            admit();
        }, static () => true, lifetime.Token);

        Assert.Equal(ProjectFolderPermanentStatus.Refused, result.Status);
        Assert.Equal(SkipReason.GitUnverified, result.Detail);
        Assert.Equal(0, result.ConfirmedRemoved);
        Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
    }

    [Theory]
    [InlineData("obj", "index.lock", "Owned pending index update.")]
    [InlineData("bin", "config", "[core]\nrepositoryformatversion = 0\nbare = false\nignorecase = true\n")]
    public async Task ProjectFolderPermanentTests_RefusesGitChangeAfterHeldPreflight(string kind, string metadata, string contents)
    {
        var changed = Path.Combine(Root, "project", ".git", metadata);
        var observed = 0;
        var fixture = await PreparePermanentFolder(kind, () =>
        {
            File.WriteAllText(changed, contents);
            observed++;
        });
        using var lifetime = new CancellationTokenSource();
        var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, fixture.Reviewed,
            static admit => admit(), static () => true, lifetime.Token);

        Assert.Equal(1, observed);
        Assert.True(result.Status == ProjectFolderPermanentStatus.Refused, result.ToString());
        Assert.Equal(SkipReason.GitUnverified, result.Detail);
        Assert.Equal(0, result.ConfirmedRemoved);
        Assert.Equal(contents, File.ReadAllText(changed));
        Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
        var relative = Path.GetRelativePath(Root, changed);
        Assert.Equal(fixture.ProjectBefore.Where(entry => entry.Path != relative),
            TreeOutsidePermanentTarget(fixture.Target).Where(entry => entry.Path != relative));
    }

    [Fact]
    public async Task ProjectFolderPermanentTests_FinalConsentRefusalPreservesTheReviewedTree()
    {
        var preflightComplete = false;
        var finalCheckRan = false;
        var fixture = await PreparePermanentFolder("obj", () => preflightComplete = true);
        using var lifetime = new CancellationTokenSource();
        var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, fixture.Reviewed,
            static admit => admit(), () =>
            {
                finalCheckRan = true;
                Assert.True(preflightComplete);
                return false;
            }, lifetime.Token);

        Assert.True(finalCheckRan);
        Assert.Equal(ProjectFolderPermanentStatus.Refused, result.Status);
        Assert.Equal(ManualPermanentReason.CommitRefused, result.Reason);
        Assert.Equal(0, result.ConfirmedRemoved);
        Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
        Assert.Equal(fixture.ProjectBefore, TreeOutsidePermanentTarget(fixture.Target));
    }

    [Fact]
    public async Task ProjectFolderPermanentTests_NativeDispositionRefusesAnOwnedNonemptyDirectory()
    {
        var fixture = await PreparePermanentFolder("obj");
        var project = Path.GetDirectoryName(fixture.Project)!;
        Assert.True(ScanPath.TryParse(project, false, out var path));
        var environment = new ScanEnvironment(new(Temp, []), static () => { }, scoped: true);
        var policy = environment.LoadPolicy(ScanSettings.Default);
        using var chain = ManualRootAnchor.Open(environment, policy.Protection, path, CleanMode.AiDev, static () => { });
        using (var directory = chain.Leaf.OpenForProjectFolderDisposition("obj", fixture.Reviewed.Tree.Entries[0]))
        {
            Assert.True(directory.Directory);
            Assert.Equal(fixture.Reviewed.Git.Candidate, directory.Identity);
            var failure = Assert.Throws<PermanentDispositionException>(directory.SetPermanentDisposition);
            Assert.Equal(145, failure.Error.NativeError); // ERROR_DIR_NOT_EMPTY
        }
        Assert.Equal(fixture.TargetBefore, Tree(fixture.Target));
        Assert.Equal(fixture.ProjectBefore, TreeOutsidePermanentTarget(fixture.Target));
    }

    [Theory]
    [InlineData("addition")]
    [InlineData("revoked")]
    [InlineData("cancelled")]
    [InlineData("settings")]
    [InlineData("catalog-revision")]
    public async Task ProjectFolderPermanentTests_StopsAfterFirstConfirmedRemoval(string change)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var turns = 0;
        var late = Path.Combine(fixture.Target, "late-notes.txt");
        var result = await fixture.Scanner.DeleteProjectFolderPermanentAsync(fixture.Plan, fixture.Reviewed, admit =>
        {
            if (++turns == 2)
            {
                if (change == "revoked")
                    return;
                if (change == "cancelled")
                    lifetime.Cancel();
                if (change == "addition")
                    Write(late, "Keep the late notes.");
                if (change == "settings")
                    Write(fixture.Settings, """{"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}""");
                if (change == "catalog-revision")
                {
                    var store = new DetectionCatalogStore(Path.GetDirectoryName(fixture.Settings)!);
                    var original = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
                    Assert.Equal(CatalogStatus.Ready, store.Save(original, original.Catalog).Status);
                }
            }
            admit();
        }, static () => true, lifetime.Token);

        Assert.True(result.Status == ProjectFolderPermanentStatus.Partial, result.ToString());
        Assert.Equal(1, result.ConfirmedRemoved);
        Assert.Equal(2, turns);
        Assert.Equal(change switch
        {
            "addition" => ManualPermanentReason.Changed,
            "revoked" => ManualPermanentReason.CommitRefused,
            "cancelled" => ManualPermanentReason.Cancelled,
            "settings" => ManualPermanentReason.PolicyUnavailable,
            "catalog-revision" => ManualPermanentReason.PolicyChanged,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        }, result.Reason);
        var after = Tree(fixture.Target);
        Assert.Single(fixture.TargetBefore.Except(after));
        if (change == "addition")
            Assert.Equal("Keep the late notes.", File.ReadAllText(late));
        Assert.All(after.Where(item => item.Path != "late-notes.txt"), item => Assert.Contains(item, fixture.TargetBefore));
        Assert.Equal(fixture.ProjectBefore, TreeOutsidePermanentTarget(fixture.Target));
    }

    private async Task<PermanentFolderFixture> PreparePermanentFolder(string kind, Action? observeHeldPreflight = null,
        Action<string>? beforeDiscovery = null)
    {
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        Write(Path.Combine(home, "Library.cs"), "public static class Library { public static int Value => 42; }");
        Write(Path.Combine(Root, "another-project", "keep.txt"), "A synthetic neighboring project.");
        var git = Path.Combine(home, ".git");
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, name));
        Write(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Write(Path.Combine(git, "refs", "heads", "main"), StoreAdmissionCommit(git, StoreAdmissionObject(git, "tree", [])) + "\n");
        byte[] emptyIndex = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        File.WriteAllBytes(Path.Combine(git, "index"), [.. emptyIndex, .. SHA1.HashData(emptyIndex)]);
        // The build and regeneration must see identical project inputs, including the repository.
        await RestoreOffline(project);
        var target = obj;
        if (kind == "bin")
        {
            await BuildLibrary(project, "Debug");
            await BuildLibrary(project, "Release");
            target = Path.Combine(home, "bin");
        }
        else
            Write(Path.Combine(home, "bin", "sibling.txt"), "An unrelated owned sibling output.");

        var settings = Path.Combine(Temp, "settings.json");
        var context = new ScanProtectionContext(Temp, [], settings);
        var scanner = observeHeldPreflight is null
            ? WindowsScanner.CreateIsolatedPermanentScanner(context, new TestClock(Now))
            : WindowsScanner.CreateIsolatedProjectFolderPermanentScanner(context, new TestClock(Now), observeHeldPreflight);
        var plan = await Prepare(scanner, home);
        beforeDiscovery?.Invoke(target);
        var finding = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), folder => folder.FullPath == target);
        var reviewed = Assert.IsType<ProjectFolderSnapshot>(await scanner.ObserveProjectFolderAsync(plan, finding, default));
        return new(scanner, plan, reviewed, project, settings, target, Tree(target), TreeOutsidePermanentTarget(target));
    }

    private (string Path, string? Digest)[] TreeOutsidePermanentTarget(string target) =>
        Tree(Root).Where(entry => !entry.Path.StartsWith(Path.GetRelativePath(Root, target) + "\\", StringComparison.Ordinal) &&
            !entry.Path.StartsWith("Temp\\", StringComparison.Ordinal)).ToArray();

    private sealed record PermanentFolderFixture(WindowsScanner Scanner, ManualScanPlan Plan, ProjectFolderSnapshot Reviewed,
        string Project, string Settings, string Target, (string Path, string? Digest)[] TargetBefore,
        (string Path, string? Digest)[] ProjectBefore);
}

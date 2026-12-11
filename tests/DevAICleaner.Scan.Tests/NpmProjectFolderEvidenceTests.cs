using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class NpmProjectFolderEvidenceTests : Fixture
{
    // Owned npm 11.12.1 pack output from the whole-tree regeneration fixture; no npm execution here.
    private const string Packed = "H4sIAAAAAAAC/+3TSwrCMBCA4VkL3iHMWuNEkwi9hicIbahVm4Q2Pop4d0GlG12WgiXfZmB2A/MHkx9NaVfhPfmh9Q4GRkRaSvZr/6KIwUZpEkJrkgxICCUFA4IRnNtoGiAa4EgiYv38E3d0praYYVGqpb86W+ACL7ZpK+8wQ8GJEz7mM0gmKfT9dydvCh5vEcbuf7396l+q1P8odp2LexurnLlQs88XpNyTJEkm7wlLSravAAwAAA==";
    private const string Integrity = "sha512-y6G8sWp9mIdkEDyR+z7rpo3ldna6DVWHWXXeXLmwYBXmbrEMj5Dr5FkUxiTpJFQK1+qYRw5pvSJnvQA6D/vTzw==";
    private const string RootManifest = """{"name":"dg5-root","version":"1.0.0","private":true,"dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}}""";
    private const string PackageManifest = """{"name":"dg5-owned","version":"1.0.0"}""" + "\r\n";
    private const string Payload = "Synthetic npm payload\r\n";

    private string Project => Path.Combine(Root, "project");
    private string Tree => Path.Combine(Project, "node_modules");
    private string Package => Path.Combine(Tree, "dg5-owned");
    private string Archive => Path.Combine(Project, "dg5-owned-1.0.0.tgz");
    private string PayloadPath => Path.Combine(Package, "payload.txt");
    private string RootLock => Path.Combine(Project, "package-lock.json");
    private string HiddenLock => Path.Combine(Tree, ".package-lock.json");

    [Theory]
    [InlineData(-40)]
    [InlineData(2)]
    public async Task MatchesTheExactOwnedTreeRegardlessOfAgeWithoutChangingLegacyReports(int ageDays)
    {
        Seed();
        File.SetLastWriteTimeUtc(PayloadPath, Now.UtcDateTime.AddDays(ageDays));
        var files = Directory.GetFiles(Project, "*", SearchOption.AllDirectories).ToDictionary(path => path, Hash);
        var scanner = Scanner();
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "fixture", "keep.data", 0, 1))]);
        var setup = await scanner.PrepareCatalogManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [Project]), catalog);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var before = await scanner.ScanManualProjectFoldersAsync(plan);

        var finding = await scanner.InspectNpmProjectFolderAsync(plan);

        Assert.NotNull(finding);
        Assert.Equal(Project, finding.ProjectPath);
        Assert.Equal(Tree, finding.FullPath);
        Assert.NotEqual(Guid.Empty, finding.ProjectIdentity.FileId);
        Assert.Equal(new[] { "", ".package-lock.json", "dg5-owned", "dg5-owned/package.json", "dg5-owned/payload.txt" },
            finding.Entries.Select(entry => entry.RelativePath));
        Assert.Equal(new[] { true, false, true, false, false }, finding.Entries.Select(entry => entry.Directory));
        Assert.Equal(new[] { "dg5-owned-1.0.0.tgz", "package-lock.json", "package.json" },
            finding.Inputs.Select(entry => entry.RelativePath));
        Assert.All(finding.Entries.Concat(finding.Inputs), entry => Assert.NotEqual(Guid.Empty, entry.Identity.FileId));
        Assert.All(finding.Entries.Where(entry => !entry.Directory), entry =>
            Assert.Equal(files[Path.Combine(Tree, entry.RelativePath.Replace('/', '\\'))], entry.Sha256));
        var after = await scanner.ScanManualProjectFoldersAsync(plan);
        var oldItem = Assert.Single(before.Scan.Items);
        var currentItem = Assert.Single(after.Scan.Items);
        Assert.Equal(Path.Combine(Project, "keep.data"), oldItem.FullPath);
        Assert.Equal(before.Scan.Status, after.Scan.Status);
        Assert.Equal((oldItem.FullPath, oldItem.Kind, oldItem.Identity, oldItem.EstimatedBytes, oldItem.Snapshot),
            (currentItem.FullPath, currentItem.Kind, currentItem.Identity, currentItem.EstimatedBytes, currentItem.Snapshot));
        Assert.Empty(before.ProjectFolders);
        Assert.Empty(after.ProjectFolders);
        Assert.Null(before.Npm);
        Assert.Null(after.Npm);
        var plain = await scanner.ScanManualAsync(plan);
        Assert.Equal(before.Scan.Status, plain.Status);
        Assert.Equal(before.Scan.Omissions, plain.Omissions);
        Assert.Equal(oldItem.FullPath, Assert.Single(plain.Items).FullPath);
        Assert.Equal(files.OrderBy(pair => pair.Key), Directory.GetFiles(Project, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, Hash).OrderBy(pair => pair.Key));
    }

    [Theory]
    [InlineData("installed-edit")]
    [InlineData("missing-payload")]
    [InlineData("extra-package-file")]
    [InlineData("extra-tree-directory")]
    [InlineData("changed-archive")]
    [InlineData("unsupported-archive")]
    [InlineData("truncated-archive")]
    [InlineData("old-lock")]
    [InlineData("hidden-lock-only")]
    [InlineData("hidden-lock-mismatch")]
    [InlineData("manifest-out-of-sync")]
    [InlineData("invalid-json-text")]
    [InlineData("workspace")]
    [InlineData("scripts")]
    [InlineData("link-entry")]
    [InlineData("remote-entry")]
    [InlineData("project-config")]
    public async Task RefusesIncompleteOrUnsupportedProducerEvidence(string change)
    {
        Seed();
        switch (change)
        {
            case "installed-edit": Write(PayloadPath, "Synthetic npm Payload\r\n"); break;
            case "missing-payload": File.Delete(PayloadPath); break;
            case "extra-package-file": Write(Path.Combine(Package, "notes.txt"), "not installed"); break;
            case "extra-tree-directory": Directory.CreateDirectory(Path.Combine(Tree, "other")); break;
            case "changed-archive": Write(Archive, "another artifact"); break;
            case "unsupported-archive":
                Write(Archive, "ordinary file, not a tarball");
                WriteLocks("sha512-" + Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(Archive))));
                break;
            case "truncated-archive":
                var truncated = Convert.FromBase64String(Packed)[..^6];
                File.WriteAllBytes(Archive, truncated);
                WriteLocks("sha512-" + Convert.ToBase64String(SHA512.HashData(truncated)));
                break;
            case "old-lock": Edit(RootLock, json => json["lockfileVersion"] = 2); break;
            case "hidden-lock-only": File.Delete(RootLock); break;
            case "hidden-lock-mismatch": Edit(HiddenLock, json => json["packages"]!["node_modules/dg5-owned"]!["version"] = "1.0.1"); break;
            case "manifest-out-of-sync": Edit(Path.Combine(Project, "package.json"), json => json["version"] = "1.0.1"); break;
            case "invalid-json-text": Write(Path.Combine(Project, "package.json"), RootManifest.Replace("dg5-root", """\uD800""", StringComparison.Ordinal)); break;
            case "workspace": Edit(Path.Combine(Project, "package.json"), json => json["workspaces"] = new JsonArray("packages/*")); break;
            case "scripts": Edit(Path.Combine(Project, "package.json"), json => json["scripts"] = new JsonObject { ["install"] = "unexecuted" }); break;
            case "link-entry": Edit(RootLock, json => json["packages"]!["node_modules/dg5-owned"]!["link"] = true); break;
            case "remote-entry": Edit(RootLock, json => json["packages"]!["node_modules/dg5-owned"]!["resolved"] = "https://example.invalid/fixture.tgz"); break;
            case "project-config": Write(Path.Combine(Project, ".npmrc"), "# synthetic config marker"); break;
        }

        var scanner = Scanner();
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(await Prepare(scanner, Project)));
    }

    [Theory]
    [InlineData("directory-stream")]
    [InlineData("file-stream")]
    [InlineData("linked-folder")]
    [InlineData("read-only-archive")]
    [InlineData("catalog-protected")]
    [InlineData("locked-file")]
    public async Task DoesNotTraverseExcludedOrUnavailableObjects(string change)
    {
        Seed();
        var scanner = Scanner();
        var request = new ManualScanRequest(CleanMode.AiDev, ManualScopeKind.Folders, [Project]);
        if (change == "catalog-protected")
        {
            var catalog = DetectionCatalog.Factory.WithAdditionalProtectedPaths([Archive]);
            var setup = await scanner.PrepareCatalogManualAsync(request, catalog);
            Assert.Equal(ScanStatus.Complete, setup.Status);
            var protectedPlan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
            Assert.Null(await scanner.InspectNpmProjectFolderAsync(protectedPlan));
            Assert.Empty((await scanner.ScanManualProjectFoldersAsync(protectedPlan, inspectNpm: true)).Npm!.Folders);
            return;
        }

        var plan = await Prepare(scanner, Project);
        switch (change)
        {
            case "directory-stream": File.WriteAllText(Package + ":fixture", "owned stream"); break;
            case "file-stream": File.WriteAllText(PayloadPath + ":fixture", "owned stream"); break;
            case "linked-folder":
                var outside = Path.Combine(Root, "saved-package");
                Directory.Move(Package, outside);
                Directory.CreateSymbolicLink(Package, outside);
                break;
            case "read-only-archive": File.SetAttributes(Archive, File.GetAttributes(Archive) | FileAttributes.ReadOnly); break;
        }
        using var locked = change == "locked-file" ? File.Open(PayloadPath, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(plan));
        Assert.Empty((await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true)).Npm!.Folders);
    }

    [Fact]
    public async Task RequiresTheExactLiveManualRootAndEnoughTimeAndEntries()
    {
        Seed();
        var scanner = Scanner();
        var plan = await Prepare(scanner, Project);
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(await Prepare(scanner, Root)));
        Assert.Null(await Scanner().InspectNpmProjectFolderAsync(plan));
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(plan, new CancellationToken(canceled: true)));
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(await Prepare(scanner, Project, new(1, 1, TimeSpan.FromSeconds(10)))));
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(await Prepare(scanner, Project, new(100, 1, TimeSpan.FromTicks(1)))));
        Directory.Move(Project, Path.Combine(Root, "original"));
        Seed();
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(plan));
    }

    [Fact]
    public async Task DiscoversOnlyQualifiedTreesInVisiblePreparedBranches()
    {
        var container = Directory.CreateDirectory(Path.Combine(Root, "container")).FullName;
        var nested = Path.Combine(container, "nested");
        var pruned = Path.Combine(container, "repo");
        var outside = Path.Combine(Root, "unselected");
        Seed(nested);
        Seed(Project);
        Seed(pruned);
        Seed(outside);
        Seed(Path.Combine(container, "obj", "under-obj"));
        Directory.CreateDirectory(Path.Combine(pruned, ".git"));
        Directory.CreateDirectory(Path.Combine(container, "name-only", "node_modules"));
        var scanner = Scanner();
        var setup = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
            [container, Project, nested]));
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        Assert.Contains(setup.Roots, root => root.Selection == nested && root.Omission == SkipReason.DuplicateRoot);

        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);

        Assert.Equal(ScanStatus.Complete, report.Scan.Status);
        Assert.Empty(report.Scan.Items);
        Assert.Empty(report.ProjectFolders);
        var npm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Equal(new[] { (Path.Combine(nested, "node_modules"), container), (Tree, Project) },
            npm.Folders.Select(folder => (folder.FullPath, folder.SearchRoot)));
        Assert.True(npm.Omissions.ContainsKey(SkipReason.NestedRepository));
        Assert.True(npm.Omissions.ContainsKey(SkipReason.MissingProjectContext));
        Assert.Null(await scanner.InspectNpmProjectFolderAsync(plan));
    }

    [Fact]
    public async Task LockedPayloadDoesNotPublishAPathOrClaimCompleteCoverage()
    {
        Seed();
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        using var locked = File.Open(PayloadPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
        var npm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Empty(npm.Folders);
        Assert.NotEmpty(npm.Omissions);
        Assert.Empty(report.Scan.Items);
    }

    [Fact]
    public async Task SharesEntryAllowanceWithTheWalkAndAcrossAllProofs()
    {
        Seed();
        var second = Path.Combine(Root, "second");
        Seed(second);
        var scanner = Scanner();
        var limits = new ScanLimits(30, 20, TimeSpan.FromSeconds(10));
        foreach (var single in new[] { Project, second })
            Assert.Single((await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, single, limits),
                inspectNpm: true)).Npm!.Folders);
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
            [Project, second], limits: limits));
        var report = await scanner.ScanManualProjectFoldersAsync(
            Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan), inspectNpm: true);
        Assert.Equal(ScanStatus.Complete, report.Scan.Status);
        Assert.Empty(report.Scan.Items);
        var npm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Empty(npm.Folders);
        Assert.True(npm.Omissions.ContainsKey(SkipReason.EntryLimit));
    }

    [Fact]
    public async Task LimitsCandidateCollectionAcrossRoots()
    {
        Seed();
        var second = Path.Combine(Root, "second");
        Seed(second);
        var scanner = Scanner();
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
            [Project, second], limits: new(100, 1, TimeSpan.FromSeconds(10))));
        var report = await scanner.ScanManualProjectFoldersAsync(
            Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan), inspectNpm: true);
        var npm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Equal(Tree, Assert.Single(npm.Folders).FullPath);
        Assert.True(npm.Omissions.ContainsKey(SkipReason.CandidateLimit));
        Assert.Empty(report.Scan.Items);
    }

    [Fact]
    public async Task RootReplacedAfterTheWalkCannotPublishAnNpmFinding()
    {
        Seed();
        var scanner = Scanner();
        var plan = await Prepare(scanner, Project);
        var replaced = false;
        var progress = new InlineProgress(snapshot =>
        {
            if (snapshot.Totals.EntriesVisited == 0)
                return;
            Assert.False(replaced);
            Directory.Move(Project, Path.Combine(Root, "retired"));
            Seed();
            replaced = true;
        });
        var report = await scanner.ScanManualProjectFoldersAsync(plan, progress: progress, inspectNpm: true);
        Assert.True(replaced);
        var npm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Empty(npm.Folders);
        Assert.True(npm.Omissions.ContainsKey(SkipReason.ObjectChanged));
    }

    [Fact]
    public async Task CancelledScopeCannotPublishAnNpmFinding()
    {
        Seed();
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        using var cancellation = new CancellationTokenSource();
        var entered = false;
        var report = await scanner.ScanManualProjectFoldersAsync(plan, cancellation.Token,
            new InlineProgress(_ => { entered = true; cancellation.Cancel(); }), inspectNpm: true);
        if (scanner.ActiveRead is { } worker)
            await worker;
        Assert.True(entered);
        Assert.Equal(ScanStatus.Cancelled, report.Scan.Status);
        Assert.Null(report.Npm);
        Assert.Empty(report.Scan.Items);
    }

    [Fact]
    public async Task WallDeadlineCannotPublishAnNpmFinding()
    {
        Seed();
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root, new(100, 5, TimeSpan.FromTicks(1)));
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
        if (scanner.ActiveRead is { } worker)
            await worker;
        Assert.Equal(ScanStatus.Partial, report.Scan.Status);
        Assert.True(report.Scan.Omissions.ContainsKey(SkipReason.ElapsedLimit));
        Assert.Null(report.Npm);
    }

    private sealed class InlineProgress(Action<ManualScanProgress> report) : IProgress<ManualScanProgress>
    {
        public void Report(ManualScanProgress value) => report(value);
    }

    private void Seed(string? project = null)
    {
        project ??= Project;
        var package = Path.Combine(project, "node_modules", "dg5-owned");
        Write(Path.Combine(project, "package.json"), RootManifest);
        File.WriteAllBytes(Path.Combine(project, "dg5-owned-1.0.0.tgz"), Convert.FromBase64String(Packed));
        WriteLocks(Integrity, project);
        Write(Path.Combine(package, "package.json"), PackageManifest);
        Write(Path.Combine(package, "payload.txt"), Payload);
        Write(Path.Combine(project, "keep.data"), "unrelated project sibling");
    }

    private void WriteLocks(string integrity, string? project = null)
    {
        var rootEntry = JsonNode.Parse(RootManifest)!.AsObject();
        rootEntry.Remove("private");
        var entry = new JsonObject { ["version"] = "1.0.0", ["resolved"] = "file:dg5-owned-1.0.0.tgz", ["integrity"] = integrity };
        var packages = new JsonObject { [""] = rootEntry, ["node_modules/dg5-owned"] = entry };
        var lockfile = new JsonObject
        {
            ["name"] = "dg5-root", ["version"] = "1.0.0", ["lockfileVersion"] = 3, ["requires"] = true, ["packages"] = packages
        };
        project ??= Project;
        Write(Path.Combine(project, "package-lock.json"), lockfile.ToJsonString());
        packages.Remove("");
        Write(Path.Combine(project, "node_modules", ".package-lock.json"), lockfile.ToJsonString());
    }

    private static void Edit(string path, Action<JsonNode> edit)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        edit(json);
        Write(path, json.ToJsonString());
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<ManualScanPlan> Prepare(WindowsScanner scanner, string root, ScanLimits? limits = null)
    {
        var setup = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [root], limits: limits));
        Assert.Equal(ScanStatus.Complete, setup.Status);
        return Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
    }
}

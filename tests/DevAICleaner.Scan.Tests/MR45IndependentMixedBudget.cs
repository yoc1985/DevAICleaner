using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Fact]
    public async Task MR45MixedBudget_RetainsExplicitImportsAtEntryCap()
    {
        var (explicitHome, explicitObj) = await BuildMixedBudgetProject("mr35-explicit", defaultLanguage: false);
        var (defaultHome, defaultObj) = await BuildMixedBudgetProject("new-default", defaultLanguage: true);
        var scanner = Scanner();
        string[] roots = [explicitHome, defaultHome];
        var marker = Path.Combine(defaultHome, "Example.csproj");
        var exact = File.ReadAllText(marker);
        var expectedImports = MixedBudgetImportPaths(explicitObj);
        MixedBudgetImportPaths(defaultObj); // The default profile produces the same bytes but not MR35 evidence.

        // Find an exact entry ceiling on the same tree with the new cohort ineligible.
        // Neither the unsupported marker nor the restored marker is evaluated by the SDK.
        Write(marker, exact.Replace("</PropertyGroup>", "<LangVersion>default</LangVersion></PropertyGroup>"));
        var reference = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots));
        Assert.Equal(expectedImports, ImportPaths(reference));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(reference));
        int cap = reference.Scan.EntriesVisited;
        ManualProjectScanResult? boundedReference = null;
        for (; cap <= reference.Scan.EntriesVisited + 64; cap++)
        {
            var report = await MixedBudgetReport(scanner, roots, entries: cap);
            if (report.BuiltObjImports.Length == expectedImports.Length)
            {
                boundedReference = report;
                break;
            }
        }
        Assert.NotNull(boundedReference);
        Assert.True(cap > reference.Scan.EntriesVisited);
        Assert.Equal(expectedImports, ImportPaths(boundedReference));

        Write(marker, exact);
        var before = Tree(Root);
        var full = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots));
        Assert.Equal(expectedImports, ImportPaths(full));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome, defaultHome), BuildPaths(full));
        var bounded = await MixedBudgetReport(scanner, roots, entries: cap);
        AssertSameFlatScan(boundedReference.Scan, bounded.Scan);
        Assert.Equal(MixedBudgetBuildPaths(explicitHome),
            BuildPaths(bounded).Where(path => path.StartsWith(explicitHome + "\\", StringComparison.Ordinal)));
        Assert.Equal(before, Tree(Root));
        Assert.Equal(expectedImports, ImportPaths(bounded));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(bounded));
        Assert.Equal(1, bounded.BuildOmissions.GetValueOrDefault(SkipReason.EntryLimit));
    }

    [Fact]
    public async Task MR45MixedBudget_RetainsExplicitImportsAtCandidateCap()
    {
        var (explicitHome, explicitObj) = await BuildMixedBudgetProject("mr35-explicit", defaultLanguage: false);
        var (alpha, _) = await BuildMixedBudgetProject("default-a", defaultLanguage: true);
        var (bravo, _) = await BuildMixedBudgetProject("default-b", defaultLanguage: true);
        var scanner = Scanner();
        string[] roots = [explicitHome, alpha, bravo];
        var before = Tree(Root);
        var full = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots));
        var expectedImports = MixedBudgetImportPaths(explicitObj);
        Assert.Equal(expectedImports, ImportPaths(full));
        Assert.Equal(MixedBudgetBuildPaths(roots), BuildPaths(full));
        Assert.Empty(full.Scan.Items);

        // Two existing build rows and two import proofs leave room for only half of the new cohort.
        var bounded = await MixedBudgetReport(scanner, roots, candidates: 6);
        AssertSameFlatScan(full.Scan, bounded.Scan);
        Assert.Equal(MixedBudgetBuildPaths(explicitHome),
            BuildPaths(bounded).Where(path => path.StartsWith(explicitHome + "\\", StringComparison.Ordinal)));
        Assert.Equal(before, Tree(Root));
        Assert.Equal(expectedImports, ImportPaths(bounded));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(bounded));
        Assert.Equal(1, bounded.BuildOmissions.GetValueOrDefault(SkipReason.CandidateLimit));
    }

    [Fact]
    public async Task MR45MixedBudget_RetainsNpmInCombinedReportAtCandidateCap()
    {
        var (explicitHome, explicitObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (alpha, _) = await BuildMixedBudgetProject("default-a", defaultLanguage: true);
        var (bravo, _) = await BuildMixedBudgetProject("default-b", defaultLanguage: true);
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        var expected = new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm);
        var scanner = Scanner();
        string[] roots = [explicitHome, alpha, bravo, npm];
        var before = Tree(Root);
        var full = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots), inspectNpm: true);
        var fullNpm = Assert.IsType<NpmScopeObservation>(full.Npm);
        Assert.Equal(expected, Assert.Single(fullNpm.Folders));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome, alpha, bravo), BuildPaths(full));

        var bounded = await MixedBudgetReport(scanner, roots, candidates: 6, inspectNpm: true);
        AssertSameFlatScan(full.Scan, bounded.Scan);
        Assert.Equal(before, Tree(Root));
        var boundedNpm = Assert.IsType<NpmScopeObservation>(bounded.Npm);
        Assert.Equal(expected, Assert.Single(boundedNpm.Folders));
        Assert.Equal(fullNpm.Omissions.OrderBy(omission => omission.Key), boundedNpm.Omissions.OrderBy(omission => omission.Key));
        Assert.Equal(MixedBudgetImportPaths(explicitObj), ImportPaths(bounded));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(bounded));
        Assert.Equal(1, bounded.BuildOmissions.GetValueOrDefault(SkipReason.CandidateLimit));

        // The npm row costs one candidate too: build rows and imports alone would fit at eight.
        var oneShort = await MixedBudgetReport(scanner, roots, candidates: 8, inspectNpm: true);
        Assert.Equal(expected, Assert.Single(Assert.IsType<NpmScopeObservation>(oneShort.Npm).Folders));
        Assert.Equal(ImportPaths(full), ImportPaths(oneShort));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(oneShort));
        Assert.Equal(1, oneShort.BuildOmissions.GetValueOrDefault(SkipReason.CandidateLimit));
        var exactFit = await MixedBudgetReport(scanner, roots, candidates: 9, inspectNpm: true);
        Assert.Equal(expected, Assert.Single(Assert.IsType<NpmScopeObservation>(exactFit.Npm).Folders));
        Assert.Equal(ImportPaths(full), ImportPaths(exactFit));
        Assert.Equal(BuildPaths(full), BuildPaths(exactFit));
        Assert.DoesNotContain(SkipReason.CandidateLimit, exactFit.BuildOmissions.Keys);
        Assert.Equal(before, Tree(Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MR45DefaultProfile_InterruptedDeferredRecheckDoesNotPublishNewRows(bool cancel)
    {
        var (explicitHome, explicitObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (added, _) = await BuildMixedBudgetProject("default", defaultLanguage: true);
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        string[] roots = [explicitHome, added, npm];
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(5);
        var clock = new ImportBoundaryClock(frames =>
        {
            if (frames.Contains("CompleteDefaultBuildInspection") && frames.Contains("RecheckProjectFolder") &&
                entered.TrySetResult())
                Assert.True(release.Wait(watchdog));
        });
        var scanner = Scanner(clock);
        var before = Tree(Root);
        var full = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, roots), inspectNpm: true);
        Assert.Equal(MixedBudgetImportPaths(explicitObj), ImportPaths(full));
        Assert.Equal(MixedBudgetBuildPaths(explicitHome, added), BuildPaths(full));
        var fullNpm = Assert.IsType<NpmScopeObservation>(full.Npm);
        Assert.Equal(new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm), Assert.Single(fullNpm.Folders));

        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, TimeSpan.FromSeconds(2));
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, preparation.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
        clock.Enabled = true;
        var pending = scanner.ScanManualProjectFoldersAsync(plan, cancellation.Token, inspectNpm: true);
        try
        {
            var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
            Assert.True(first == entered.Task, first == pending ? $"Scan finished first: {(await pending).Scan.Status}" : null);
            if (cancel)
                cancellation.Cancel();
            var report = await pending.WaitAsync(watchdog);
            if (cancel)
            {
                Assert.Equal(ScanStatus.Cancelled, report.Scan.Status);
                Assert.Empty(report.Scan.Items);
                Assert.Empty(report.ProjectFolders);
                Assert.Empty(report.BuiltObjImports);
                Assert.Null(report.Npm);
            }
            else
            {
                AssertSameFlatScan(full.Scan, report.Scan);
                var elapsedNpm = Assert.IsType<NpmScopeObservation>(report.Npm);
                Assert.Equal(Assert.Single(fullNpm.Folders), Assert.Single(elapsedNpm.Folders));
                Assert.Equal(fullNpm.Omissions.OrderBy(omission => omission.Key), elapsedNpm.Omissions.OrderBy(omission => omission.Key));
                Assert.Equal(ImportPaths(full), ImportPaths(report));
                Assert.Equal(MixedBudgetBuildPaths(explicitHome), BuildPaths(report));
                Assert.Equal(1, report.BuildOmissions.GetValueOrDefault(SkipReason.ElapsedLimit));
            }
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(watchdog);
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(watchdog);
        }
        Assert.Equal(before, Tree(Root));
    }

    private static readonly string[] MixedBudgetConfigurations = ["Debug", "Release"];

    private async Task<(string Home, string Obj)> BuildMixedBudgetProject(string name, bool defaultLanguage)
    {
        var home = Path.Combine(Root, name);
        var (project, obj) = CreateProject(home);
        Write(project, defaultLanguage ? IndependentMarker.Replace("<LangVersion>14.0</LangVersion>", "") : IndependentMarker);
        Write(Path.Combine(home, "Audit.cs"), "public sealed class Audit { public List<string>? Values { get; set; } }");
        CreateAdmissionRepository(home);
        await RestoreOffline(project);
        foreach (var config in MixedBudgetConfigurations)
            await CompileIndependent(project, config);
        return (home, obj);
    }

    private static async Task<ManualProjectScanResult> MixedBudgetReport(WindowsScanner scanner, string[] roots,
        int? entries = null, int? candidates = null, bool inspectNpm = false)
    {
        var limits = new ScanLimits(entries ?? ScanLimits.Default.MaxEntries,
            candidates ?? ScanLimits.Default.MaxCandidates, ScanLimits.Default.MaxElapsed);
        var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        return await scanner.ScanManualProjectFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan), inspectNpm: inspectNpm);
    }

    private static string[] MixedBudgetImportPaths(string obj)
    {
        var paths = MixedBudgetConfigurations.Select(config => GlobalUsingsPath(obj, config)).ToArray();
        Assert.All(paths, path => Assert.Equal(GlobalUsingsSha256, HashFile(path)));
        return paths;
    }

    private static IEnumerable<string> BuildPaths(ManualProjectScanResult result) =>
        result.ProjectFolders.OfType<DotnetBuildFolderObservation>().Select(folder => folder.FullPath).Order(StringComparer.Ordinal);

    private static IEnumerable<string> MixedBudgetBuildPaths(params string[] roots) =>
        roots.SelectMany(root => MixedBudgetConfigurations.Select(config => Path.Combine(root, "bin", config, "net10.0")))
            .Order(StringComparer.Ordinal);

    // Same owned pack bytes as NpmProjectFolderEvidenceTests. No npm command is run.
    private static void SeedMixedBudgetNpm(string project)
    {
        const string packed = "H4sIAAAAAAAC/+3TSwrCMBCA4VkL3iHMWuNEkwi9hicIbahVm4Q2Pop4d0GlG12WgiXfZmB2A/MHkx9NaVfhPfmh9Q4GRkRaSvZr/6KIwUZpEkJrkgxICCUFA4IRnNtoGiAa4EgiYv38E3d0praYYVGqpb86W+ACL7ZpK+8wQ8GJEz7mM0gmKfT9dydvCh5vEcbuf7396l+q1P8odp2LexurnLlQs88XpNyTJEkm7wlLSravAAwAAA==";
        const string dependency = "\"dependencies\":{\"dg5-owned\":\"file:dg5-owned-1.0.0.tgz\"}";
        const string rootFields = "\"name\":\"dg5-root\",\"version\":\"1.0.0\",";
        const string lockFields = rootFields + "\"lockfileVersion\":3,\"requires\":true,\"packages\":{";
        const string lockedPackage = """
            "node_modules/dg5-owned":{"version":"1.0.0","resolved":"file:dg5-owned-1.0.0.tgz","integrity":"sha512-y6G8sWp9mIdkEDyR+z7rpo3ldna6DVWHWXXeXLmwYBXmbrEMj5Dr5FkUxiTpJFQK1+qYRw5pvSJnvQA6D/vTzw=="}
            """;
        var modules = Path.Combine(project, "node_modules");
        var package = Path.Combine(modules, "dg5-owned");
        Write(Path.Combine(project, "package.json"), "{" + rootFields + "\"private\":true," + dependency + "}");
        File.WriteAllBytes(Path.Combine(project, "dg5-owned-1.0.0.tgz"), Convert.FromBase64String(packed));
        Write(Path.Combine(project, "package-lock.json"), "{" + lockFields + "\"\":{" + rootFields + dependency + "}," + lockedPackage + "}}");
        Write(Path.Combine(modules, ".package-lock.json"), "{" + lockFields + lockedPackage + "}}");
        Write(Path.Combine(package, "package.json"), """{"name":"dg5-owned","version":"1.0.0"}""" + "\r\n");
        Write(Path.Combine(package, "payload.txt"), "Synthetic npm payload\r\n");
    }
}

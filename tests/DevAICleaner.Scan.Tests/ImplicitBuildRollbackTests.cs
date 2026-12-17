using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Fact]
    public async Task MR72Fix_CompletedImplicitCohortDoesNotPublishDiscardedNullableOmissions()
    {
        var (compiler, compilerObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (nullable, _) = await BuildNullableMixedBudgetProject(compilerObj);
        var (last, marker) = await BuildOwnedProfile("implicit", ImplicitProfileMarker, "Release");
        var earlierRefusal = SeedBuildRefusal("default-unclassified", DefaultProfileMarker);
        var discardedRefusal = SeedBuildRefusal("a-nullable-unclassified");
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        string[] roots = [last, discardedRefusal, nullable, npm, earlierRefusal, compiler];
        var scanner = Scanner();

        Write(marker, ImplicitProfileMarker.Replace(">enable<", ">disable<", StringComparison.Ordinal));
        var referenceBytes = Tree(Root);
        var reference = await MixedBudgetReport(scanner, roots, inspectNpm: true);
        Assert.Equal(MixedBudgetBuildPaths(compiler, nullable), BuildPaths(reference));
        var npmRows = AssertRollbackReportControls(reference, compilerObj, npm);
        Assert.Equal(2, reference.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact));
        // Charge both compiler rows and leave just one of the two remaining nullable row slots.
        var earlierCost = reference.Scan.Items.Length + 2 + reference.BuiltObjImports.Length + npmRows;
        var oneShort = await MixedBudgetReport(scanner, roots, candidates: earlierCost + 1, inspectNpm: true);
        AssertPairedBuildDiagnostics(oneShort.ProjectFolders, compiler);
        Assert.Equal(1, oneShort.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact));
        Assert.DoesNotContain(SkipReason.CandidateLimit, oneShort.BuildOmissions.Keys);
        AssertSameCombinedReport(reference with
        {
            ProjectFolders = reference.ProjectFolders.Where(row => row.SearchRoot == compiler).ToImmutableArray(),
            BuildOmissions = reference.BuildOmissions.SetItem(SkipReason.UnclassifiedArtifact, 1)
        }, oneShort);
        AssertSameCombinedReport(reference,
            await MixedBudgetReport(scanner, roots, candidates: earlierCost + 2, inspectNpm: true));
        Assert.Equal(referenceBytes, Tree(Root));

        Write(marker, ImplicitProfileMarker);
        var before = Tree(Root);
        var lastRow = new DotnetBuildFolderObservation(Path.Combine(last, "bin", "Release", "net10.0"), last);
        var full = await MixedBudgetReport(scanner, roots, inspectNpm: true);
        AssertSameCombinedReport(reference with { ProjectFolders = reference.ProjectFolders.Add(lastRow) }, full);
        AssertSameCombinedReport(reference,
            await MixedBudgetReport(scanner, roots, candidates: earlierCost + 2, inspectNpm: true));
        var bounded = await MixedBudgetReport(scanner, roots, candidates: earlierCost + 1, inspectNpm: true);
        Assert.Equal(oneShort.ProjectFolders.Add(lastRow).AsEnumerable(), bounded.ProjectFolders.AsEnumerable());
        Assert.Equal(before, Tree(Root));
        // Only the default refusal survives. Neither the nullable refusal nor its cap interruption belongs here.
        AssertSameCombinedReport(oneShort with { ProjectFolders = oneShort.ProjectFolders.Add(lastRow) }, bounded);
    }

    [Fact]
    public async Task MR72Fix_CooperativeNullableReportDeadlineSettlesOnceWithoutStartingImplicit()
    {
        var (compiler, compilerObj) = await BuildMixedBudgetProject("explicit", defaultLanguage: false);
        var (older, _) = await BuildOwnedProfile("default", DefaultProfileMarker, "Debug");
        var (nullable, _) = await BuildOwnedProfile("nullable", NullableProfileMarker, "Release");
        var (last, _) = await BuildOwnedProfile("implicit", ImplicitProfileMarker, "Debug");
        var earlierRefusal = SeedBuildRefusal("default-unclassified", DefaultProfileMarker);
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        string[] roots = [last, older, nullable, compiler, earlierRefusal, npm];

        var before = Tree(Root);
        var full = await MixedBudgetReport(Scanner(), roots, inspectNpm: true);
        var olderRow = new DotnetBuildFolderObservation(Path.Combine(older, "bin", "Debug", "net10.0"), older);
        var nullableRow = new DotnetBuildFolderObservation(Path.Combine(nullable, "bin", "Release", "net10.0"), nullable);
        var lastRow = new DotnetBuildFolderObservation(Path.Combine(last, "bin", "Debug", "net10.0"), last);
        AssertPairedBuildDiagnostics(full.ProjectFolders.Take(2), compiler);
        Assert.Equal<ProjectFolderObservation>([olderRow, nullableRow, lastRow], full.ProjectFolders.Skip(2));
        AssertRollbackReportControls(full, compilerObj, npm);
        Assert.Equal(1, full.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact));
        Assert.DoesNotContain(SkipReason.ElapsedLimit, full.BuildOmissions.Keys);

        var budget = TimeSpan.FromSeconds(30);
        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, budget);
        const string defaultPhase = "CompleteDefaultBuildInspection";
        const string nullablePhase = "CompleteNullableBuildInspection";
        string? rechecking = null;
        var implicitStarted = false;
        var clock = new DeferredBuildBoundaryClock(2, frames =>
        {
            // Watch even after the clock has expired: merely deduplicating the omission must not pass.
            implicitStarted |= frames.Contains("CompleteImplicitBuildInspection");
            if (!frames.Contains("RecheckProjectFolder"))
                return false;
            rechecking = frames.Contains(defaultPhase) ? defaultPhase : frames.Contains(nullablePhase) ? nullablePhase : null;
            return rechecking is not null;
        }, () =>
        {
            Assert.Equal(nullablePhase, rechecking); // The earlier default recheck was hit first.
            return budget.Ticks;
        });
        var scanner = Scanner(clock);
        var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, scope.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan);
        clock.Armed = true;
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
        Assert.Equal(2, clock.CheckpointsReached);
        var earlier = full.ProjectFolders.Take(3).ToImmutableArray();
        Assert.Equal(earlier.AsEnumerable(), report.ProjectFolders.AsEnumerable());
        Assert.Equal(before, Tree(Root));
        AssertSameCombinedReport(full with
        {
            ProjectFolders = earlier,
            BuildOmissions = full.BuildOmissions.Add(SkipReason.ElapsedLimit, 1)
        }, report);
        Assert.False(implicitStarted, "The implicit cohort entered a checkpoint after the nullable deadline.");
    }

    private static int AssertRollbackReportControls(ManualProjectScanResult report, string compilerObj, string npm)
    {
        Assert.Equal(ScanStatus.Complete, report.Scan.Status);
        AssertExactImports(report, compilerObj, "Debug", "Release");
        var observedNpm = Assert.IsType<NpmScopeObservation>(report.Npm);
        Assert.Equal(new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm), Assert.Single(observedNpm.Folders));
        Assert.True(observedNpm.Omissions.GetValueOrDefault(SkipReason.MissingProjectContext) > 0);
        return observedNpm.Folders.Length;
    }
}

using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private static readonly TimeSpan HandoffBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandoffWatchdog = TimeSpan.FromSeconds(20);

    [Fact]
    public void MR75_ImplicitWallInterruptKeepsEarlierElapsedFallbackWithFrameworkOffAndOn() =>
        AssertEarlierHandoffAfterInterruption(DeferredBuildDisposition.Interrupted, SkipReason.Cancelled);

    [Fact]
    public void MR75_ImplicitCooperativeElapsedCannotPromoteDiscardedDiagnostics() =>
        AssertEarlierHandoffAfterInterruption(DeferredBuildDisposition.CooperativeElapsed, SkipReason.ElapsedLimit);

    private static void AssertEarlierHandoffAfterInterruption(DeferredBuildDisposition disposition, SkipReason stopReason)
    {
        var earlier = EarlierHandoffPayload();
        // The interrupted reader already discarded the new row. Its omission map is still unsettled.
        var interrupted = earlier with
        {
            BuildOmissions = earlier.BuildOmissions.SetItem(SkipReason.UnclassifiedArtifact, 2).Add(stopReason, 1)
        };
        var expected = earlier with { BuildOmissions = earlier.BuildOmissions.Add(SkipReason.ElapsedLimit, 1) };
        var withoutFramework = Assert.IsType<ManualProjectScanResult>(WindowsScanner.SelectElapsedBuildFallback(
            WindowsScanner.FrameworkFallbackFromSettledReport(false, disposition, interrupted), earlier));
        var withFramework = Assert.IsType<ManualProjectScanResult>(WindowsScanner.SelectElapsedBuildFallback(
            WindowsScanner.FrameworkFallbackFromSettledReport(true, disposition, interrupted), earlier));
        AssertSameCombinedReport(expected, withoutFramework);
        AssertFrameworkLegacyParity(withoutFramework, withFramework);
        Assert.Empty(withFramework.BuiltObjFrameworkAttributes);
    }

    [Fact]
    public void MR75_SettledImplicitPayloadWinsElapsedFallbackAtFrameworkHandoff()
    {
        const string implicitProject = @"D:\synthetic\implicit";
        var earlier = EarlierHandoffPayload();
        var settled = earlier with
        {
            ProjectFolders = earlier.ProjectFolders.Add(new DotnetBuildFolderObservation(
                Path.Combine(implicitProject, "bin", "Release", "net10.0"), implicitProject)),
            BuildOmissions = earlier.BuildOmissions.SetItem(SkipReason.UnclassifiedArtifact, 2)
        };
        Assert.Null(WindowsScanner.FrameworkFallbackFromSettledReport(false, DeferredBuildDisposition.Settled, settled));
        var checkpoint = WindowsScanner.FrameworkFallbackFromSettledReport(true, DeferredBuildDisposition.Settled, settled);
        Assert.Same(settled, WindowsScanner.SelectElapsedBuildFallback(checkpoint, earlier));
    }

    private static ManualProjectScanResult EarlierHandoffPayload()
    {
        const string earlierProject = @"D:\synthetic\earlier";
        const string npmProject = @"D:\synthetic\npm";
        var counts = ImmutableDictionary<SkipReason, int>.Empty;
        var item = new CleanItem(Path.Combine(earlierProject, "obj", "project.assets.json"), ScanCatalog.Factory.Development,
            CandidateKind.RecognizedDotnetIntermediate, default, 10, Now, "synthetic", null);
        return new ManualProjectScanResult(new(ScanStatus.Complete, [item], counts, new(7, 1, TimeSpan.Zero), 10),
            [new DotnetBuildFolderObservation(Path.Combine(earlierProject, "bin", "Debug", "net10.0"), earlierProject)])
        {
            BuildOmissions = counts.Add(SkipReason.UnclassifiedArtifact, 1),
            BuiltObjImports = [new(@"D:\synthetic\framework\obj\Debug\net10.0\Own.GlobalUsings.g.cs", GlobalUsingsSha256)],
            Npm = new([new NpmFolderObservation(Path.Combine(npmProject, "node_modules"), npmProject)],
                counts.Add(SkipReason.MissingProjectContext, 1))
        };
    }

    [Fact]
    public async Task MR75_SettledImplicitPayloadSurvivesElapsedInsideFrameworkInspection()
    {
        var fixture = await SeedImplicitFrameworkHandoff();
        var stopped = await InterruptFrameworkInspection(fixture.Roots);

        Assert.Equal(fixture.Inventory, Tree(Root));
        AssertFrameworkLegacyParity(fixture.Settled, stopped);
        Assert.Empty(stopped.BuiltObjFrameworkAttributes);
    }

    private sealed record ImplicitFrameworkHandoffFixture(string[] Roots, (string Path, string? Digest)[] Inventory,
        ManualProjectScanResult Settled);

    private async Task<ImplicitFrameworkHandoffFixture> SeedImplicitFrameworkHandoff()
    {
        var (earlier, _) = await BuildOwnedProfile("earlier-nullable", NullableProfileMarker, "Debug");
        var (last, _) = await BuildOwnedProfile("last-implicit", ImplicitProfileMarker, "Release");
        var earlierRefusal = SeedBuildRefusal("earlier-default-refusal", DefaultProfileMarker);
        var implicitRefusal = SeedBuildRefusal("last-implicit-refusal", ImplicitProfileMarker);
        var framework = Path.Combine(Root, "framework-project");
        var frameworkLeaves = SeedFrameworkProject(framework);
        var restoreHome = Path.Combine(Root, "restore-control");
        var (restoreMarker, restoreObj) = CreateProject(restoreHome);
        await RestoreOffline(restoreMarker);
        var npm = Path.Combine(Root, "npm-project");
        SeedMixedBudgetNpm(npm);
        string[] roots = [earlier, last, earlierRefusal, implicitRefusal, framework, restoreHome, npm];

        var inventory = Tree(Root);
        var scanner = Scanner();
        var plan = await Prepare(scanner, roots);
        var settled = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true);
        var optedIn = await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true, inspectBuiltObjFramework: true);

        var earlierRow = new DotnetBuildFolderObservation(Path.Combine(earlier, "bin", "Debug", "net10.0"), earlier);
        var implicitRow = new DotnetBuildFolderObservation(Path.Combine(last, "bin", "Release", "net10.0"), last);
        Assert.Equal(ScanStatus.Complete, settled.Scan.Status);
        Assert.NotEmpty(settled.Scan.Items);
        Assert.Equal<ProjectFolderObservation>([new DotnetRestoreFolderObservation(restoreObj, restoreHome), earlierRow, implicitRow],
            settled.ProjectFolders);
        Assert.Equal(2, settled.BuildOmissions.GetValueOrDefault(SkipReason.UnclassifiedArtifact));
        Assert.DoesNotContain(SkipReason.Cancelled, settled.BuildOmissions.Keys);
        Assert.DoesNotContain(SkipReason.ElapsedLimit, settled.BuildOmissions.Keys);
        Assert.Equal(frameworkLeaves.Select(path => Path.Combine(Path.GetDirectoryName(path)!, "Own.GlobalUsings.g.cs"))
            .Order(StringComparer.Ordinal), ImportPaths(settled));
        var npmReport = Assert.IsType<NpmScopeObservation>(settled.Npm);
        Assert.Equal(new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm), Assert.Single(npmReport.Folders));
        AssertFrameworkLegacyParity(settled, optedIn);
        AssertFrameworkProofs(optedIn, frameworkLeaves);
        Assert.Equal(inventory, Tree(Root));
        return new(roots, inventory, settled);
    }

    private async Task<ManualProjectScanResult> InterruptFrameworkInspection(string[] roots)
    {
        using var workerBarrier = new HandoffBarrier("framework worker checkpoint");
        var sawImplicitRecheck = false;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (IsFrameworkProjectCheckpoint(frames))
                workerBarrier.Hold();
            else if (frames.Contains("CompleteImplicitBuildInspection") && frames.Contains("InspectBuildProjects") &&
                frames.Contains("RecheckProjectFolder"))
                sawImplicitRecheck = true;
        });
        var scanner = Scanner(clock);
        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, HandoffBudget);
        var plan = await PrepareFrameworkScan(scanner, limits, roots);
        clock.Enabled = true;
        var pending = scanner.ScanManualProjectFoldersAsync(plan, CancellationToken.None,
            inspectNpm: true, inspectBuiltObjFramework: true);
        Task? worker = null;
        try
        {
            await RequireHandoffBarrier(workerBarrier, pending);
            worker = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(worker.IsCompleted);

            var report = await pending.WaitAsync(HandoffWatchdog);
            Assert.False(worker.IsCompleted);
            workerBarrier.Release();
            await worker.WaitAsync(HandoffWatchdog);
            Assert.True(workerBarrier.Passed, "Framework read did not leave through the release gate.");
            Assert.True(sawImplicitRecheck);
            return report;
        }
        finally
        {
            workerBarrier.Release();
            try { await pending.WaitAsync(HandoffWatchdog); }
            finally
            {
                if ((worker ?? scanner.ActiveRead) is { } draining)
                    await draining.WaitAsync(HandoffWatchdog);
            }
        }
    }

    private static async Task RequireHandoffBarrier(HandoffBarrier barrier, Task<ManualProjectScanResult> pending)
    {
        var first = await Task.WhenAny(barrier.Reached, pending).WaitAsync(HandoffWatchdog);
        Assert.True(first == barrier.Reached, first == pending
            ? $"Scan returned {(await pending).Scan.Status} before reaching {barrier.Name}."
            : null);
    }

    private sealed class HandoffBarrier(string name) : IDisposable
    {
        private readonly ManualResetEventSlim release = new();
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource passed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string Name => name;
        internal Task Reached => reached.Task;
        internal bool Passed => passed.Task.IsCompletedSuccessfully;

        internal void Hold()
        {
            if (!reached.TrySetResult())
                return;
            if (!release.Wait(HandoffWatchdog))
                throw new TimeoutException($"Timed out holding {Name}.");
            passed.SetResult();
        }

        internal void Release() => release.Set();
        public void Dispose() => release.Dispose();
    }
}

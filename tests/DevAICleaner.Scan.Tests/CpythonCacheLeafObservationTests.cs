using System.Security.Cryptography;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

// Pair observation checks Git and stamps up to the volume root. Unique fixture roots still share
// an ancestor whose stamp changes when another collection creates its fixture.
[CollectionDefinition(nameof(CpythonCacheLeafObservationTests), DisableParallelization = true)]
public sealed class CpythonCacheLeafObservationCollection;

[Collection(nameof(CpythonCacheLeafObservationTests))]
public sealed class CpythonCacheLeafObservationTests : Fixture
{
    private const string SourceText = "opaque fixture; do not execute";
    private const string CacheText = "opaque cache fixture, not a bytecode header";
    private string Project => Path.Combine(Root, "pkg");
    private string CacheDirectory => Path.Combine(Project, "__pycache__");
    private string Cache => Path.Combine(CacheDirectory, "mod.cpython-314.pyc");
    private string Source => Path.Combine(Project, "mod.py");
    private string Peer => Path.Combine(CacheDirectory, "peer.data");

    private static DetectionCatalog Catalog() => DetectionCatalog.Factory.WithRules([
        DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "fixture", "*.pyc", 0, 5))
    ]);

    [Fact]
    public async Task BindsTheExactPairWithoutPromotingOrReadingBytecode()
    {
        Seed();
        var scanner = Scanner();
        var (plan, scan, hit) = await Scan(scanner);

        var pair = Assert.IsType<CpythonCacheLeafObservation>(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        Assert.Equal(Project, pair.Project.FullPath);
        Assert.Equal(CacheDirectory, pair.CacheDirectory.FullPath);
        Assert.Equal(Cache, pair.Cache.FullPath);
        Assert.Equal(Source, pair.Source.FullPath);
        Assert.Equal(hit.Identity, pair.Cache.Identity);
        Assert.Equal(hit.EstimatedBytes, pair.Cache.Stamp.Size);
        Assert.NotEqual(pair.Source.Identity, pair.Cache.Identity);
        Assert.Equal(pair, await scanner.RecheckCpythonCacheLeafAsync(pair));
        Assert.Equal(CandidateKind.InspectionOnly, hit.Kind);
        Assert.False(hit.RecyclingAvailable);
        Assert.Equal(new ScanRevalidation(false, SkipReason.CustomRuleInspection), await scanner.RevalidateManualAsync(plan, hit));
        AssertIntact();
    }

    [Theory]
    [InlineData("source")]
    [InlineData("leaf")]
    [InlineData("directory")]
    [InlineData("root")]
    [InlineData("source-stamp")]
    [InlineData("cache-stamp")]
    public async Task RecheckRefusesReplacementsAndMetadataChanges(string change)
    {
        Seed();
        var scanner = Scanner();
        var (_, scan, hit) = await Scan(scanner);
        var pair = Assert.IsType<CpythonCacheLeafObservation>(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        switch (change)
        {
            case "source":
                File.Move(Source, Source + ".saved");
                Write(Source, SourceText);
                break;
            case "leaf":
                File.Move(Cache, Cache + ".saved");
                Write(Cache, CacheText);
                Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
                break;
            case "directory":
                var previous = Path.Combine(Project, "previous");
                Directory.Move(CacheDirectory, previous);
                Directory.CreateDirectory(CacheDirectory);
                File.Move(Path.Combine(previous, Path.GetFileName(Cache)), Cache);
                Write(Peer, "peer");
                Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
                break;
            case "root":
                Directory.Move(Project, Path.Combine(Root, "previous"));
                Seed();
                Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
                break;
            case "source-stamp":
                File.SetLastWriteTimeUtc(Source, Now.UtcDateTime);
                break;
            case "cache-stamp":
                File.SetLastWriteTimeUtc(Cache, Now.UtcDateTime);
                Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
                break;
        }

        Assert.Null(await scanner.RecheckCpythonCacheLeafAsync(pair));
        AssertIntact();
    }

    [Fact]
    public async Task OnlyTheLatestOriginalRowFromOneCompleteFolderScanIsAccepted()
    {
        Seed();
        var scanner = Scanner();
        var catalog = Catalog();
        var (_, scan, hit) = await Scan(scanner, catalog);
        var pair = Assert.IsType<CpythonCacheLeafObservation>(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        var copy = new CleanItem(hit.FullPath, hit.Rule, hit.Kind, hit.Identity, hit.EstimatedBytes,
            hit.LastWriteTimeUtc, hit.Snapshot, hit.InspectionReason);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, copy));
        Assert.Null(await Scanner().ObserveCpythonCacheLeafAsync(scan, hit));
        Assert.Null(await scanner.RecheckCpythonCacheLeafAsync(pair, new CancellationToken(canceled: true)));
        var (_, latest, current) = await Scan(scanner, catalog);
        Assert.Equal(hit.Snapshot, current.Snapshot);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(latest, hit));
        Assert.Null(await scanner.RecheckCpythonCacheLeafAsync(pair));
        Assert.NotNull(await scanner.ObserveCpythonCacheLeafAsync(latest, current));

        var (_, multiple, multiHit) = await Scan(scanner, selections: [Project, Project]);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(multiple, multiHit));
    }

    [Fact]
    public async Task RefusesTheOriginalCustomHitFromAPartialScan()
    {
        Seed();
        Write(Path.Combine(Project, "another.py"), SourceText);
        Write(Path.Combine(CacheDirectory, "another.cpython-314.pyc"), CacheText);
        var scanner = Scanner();
        var request = new ManualScanRequest(CleanMode.AiDev, ManualScopeKind.Folders, [Project],
            limits: new ScanLimits(100, 1, TimeSpan.FromSeconds(30)));
        var prepared = await scanner.PrepareCatalogManualAsync(request, Catalog());
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        var scan = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
        Assert.Equal(ScanStatus.Partial, scan.Status);
        var hit = Assert.Single(scan.Items);
        Assert.Equal(SkipReason.CustomRuleInspection, hit.InspectionReason);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
    }

    [Theory]
    [InlineData("__pycache__", "mod.cpython-314.opt-1.pyc", "mod.py")]
    [InlineData("__pycache__", "mod.cpython-313.pyc", "mod.py")]
    [InlineData("__pycache__", "mod.part.cpython-314.pyc", "mod.part.py")]
    [InlineData("__PYCACHE__", "mod.cpython-314.pyc", "mod.py")]
    [InlineData("nested\\__pycache__", "mod.cpython-314.pyc", "mod.py")]
    [InlineData("__pycache__", "mod.cpython-314.pyc", "mod.pyi")]
    [InlineData("__pycache__", "mod.cpython-314.pyc", "Mod.py")]
    public async Task RefusesAnyOtherRelativeShapeOrSourceName(string directory, string leaf, string source)
    {
        Write(Path.Combine(Project, directory, leaf), CacheText);
        Write(Path.Combine(Project, source), SourceText);
        var scanner = Scanner();
        var (_, scan, hit) = await Scan(scanner);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
    }

    [Fact]
    public async Task RefusesProtectedSourceEvenWhenTheCacheRowIsVisible()
    {
        Seed();
        var scanner = Scanner(Source);
        var (_, scan, hit) = await Scan(scanner);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        AssertIntact();
    }

    [Theory]
    [InlineData("protect-source")]
    [InlineData("protect-cache")]
    [InlineData("edit-rule")]
    [InlineData("same-policy-new-revision")]
    public async Task RefusesPersistedPolicyChanges(string change)
    {
        Seed();
        var preferences = Path.Combine(Root, "Preferences");
        var store = new DetectionCatalogStore(preferences);
        var initial = Assert.IsType<CatalogSnapshot>(store.Save(store.Open().Snapshot!, Catalog()).Snapshot);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], Path.Combine(preferences, "settings.json")),
            new TestClock(Now));
        var (_, scan, hit) = await Scan(scanner, initial.Catalog);
        var pair = Assert.IsType<CpythonCacheLeafObservation>(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));

        if (change == "same-policy-new-revision")
            File.AppendAllText(Path.Combine(preferences, "detection-catalog.json"), "\n");
        else
        {
            var updated = change switch
            {
                "protect-source" => initial.Catalog.WithAdditionalProtectedPaths([Source]),
                "protect-cache" => initial.Catalog.WithAdditionalProtectedPaths([Cache]),
                _ => initial.Catalog.WithRules([initial.Catalog.ForMode(CleanMode.AiDev).Single(r => !r.IsFactory)
                    .WithEnabled(false)])
            };
            Assert.NotNull(store.Save(initial, updated).Snapshot);
            Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        }
        Assert.Null(await scanner.RecheckCpythonCacheLeafAsync(pair));
        AssertIntact();
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("detection-catalog.json")]
    public async Task InitialPairRefusesScanWhenEquivalentPolicyRevisionChanged(string fileName)
    {
        Seed();
        var (store, original, scanner, changed) = SavePolicy(fileName);
        var (_, scan, hit) = await Scan(scanner, original.Catalog);

        File.AppendAllText(changed, "\n");
        var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.False(original.IsSameRevision(current));
        var before = Hashes(changed);
        var observation = await scanner.ObserveCpythonCacheLeafAsync(scan, hit);
        Assert.Equal(before, Hashes(changed));
        Assert.Null(observation);

        var (_, fresh, freshHit) = await Scan(scanner, current.Catalog);
        Assert.Equal(hit.Snapshot, freshHit.Snapshot);
        var rebound = Assert.IsType<CpythonCacheLeafObservation>(
            await scanner.ObserveCpythonCacheLeafAsync(fresh, freshHit));
        Assert.Equal(current.Revision, rebound.PolicyRevision);
        Assert.Equal(before, Hashes(changed));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("detection-catalog.json")]
    public async Task UnchangedPairBindsAndRecheckRefusesEquivalentPolicyRevisionChange(string fileName)
    {
        Seed();
        var (store, original, scanner, changed) = SavePolicy(fileName);
        var (_, scan, hit) = await Scan(scanner, original.Catalog);
        var pair = Assert.IsType<CpythonCacheLeafObservation>(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        Assert.Equal(original.Revision, pair.PolicyRevision);
        Assert.Equal(pair, await scanner.RecheckCpythonCacheLeafAsync(pair));

        File.AppendAllText(changed, "\n");
        var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.False(original.IsSameRevision(current));
        var before = Hashes(changed);
        Assert.Null(await scanner.RecheckCpythonCacheLeafAsync(pair));
        Assert.Equal(before, Hashes(changed));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("detection-catalog.json")]
    public async Task AScanOfAnOlderPreparedPlanDoesNotAdoptTheCurrentRevision(string fileName)
    {
        Seed();
        var (store, original, scanner, changed) = SavePolicy(fileName);
        var prepared = await scanner.PrepareCatalogManualAsync(
            new(CleanMode.AiDev, ManualScopeKind.Folders, [Project]), original.Catalog);
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        File.AppendAllText(changed, "\n");
        var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.False(original.IsSameRevision(current));

        var scan = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var hit = Assert.Single(scan.Items);
        Assert.Equal(SkipReason.CustomRuleInspection, hit.InspectionReason);
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        AssertIntact();
    }

    [Fact]
    public async Task UnreadableCatalogAtPreparationDoesNotBecomePairEvidenceWhenRestored()
    {
        Seed();
        var (store, original, scanner, changed) = SavePolicy("detection-catalog.json");
        var bytes = File.ReadAllBytes(changed);
        File.WriteAllText(changed, "{");
        Assert.Null(store.Open().Snapshot);

        var (_, scan, hit) = await Scan(scanner, original.Catalog);
        Assert.Equal(CandidateKind.InspectionOnly, hit.Kind);
        Assert.False(hit.RecyclingAvailable);
        File.WriteAllBytes(changed, bytes);
        Assert.True(original.IsSameRevision(store.Open().Snapshot));
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        AssertIntact();
    }

    [Theory]
    [InlineData("source-link")]
    [InlineData("cache-link")]
    [InlineData("cache-directory-link")]
    [InlineData("source-stream")]
    [InlineData("cache-stream")]
    [InlineData("cache-directory-stream")]
    [InlineData("project-stream")]
    [InlineData("cache-git")]
    [InlineData("ancestor-git")]
    public async Task RefusesLinksStreamsAndLocalGitEvenAfterAValidScan(string change)
    {
        Seed();
        var scanner = Scanner();
        var (_, scan, hit) = await Scan(scanner);
        switch (change)
        {
            case "source-link": ReplaceWithLink(Source); break;
            case "cache-link": ReplaceWithLink(Cache); break;
            case "cache-directory-link":
                var previous = Path.Combine(Project, "previous");
                Directory.Move(CacheDirectory, previous);
                Directory.CreateSymbolicLink(CacheDirectory, previous);
                break;
            case "source-stream": Write(Source + ":fixture", "stream"); break;
            case "cache-stream": Write(Cache + ":fixture", "stream"); break;
            case "cache-directory-stream": Write(CacheDirectory + ":fixture", "stream"); break;
            case "project-stream": Write(Project + ":fixture", "stream"); break;
            case "cache-git": Write(Path.Combine(CacheDirectory, ".git"), "marker only"); break;
            case "ancestor-git": Write(Path.Combine(Root, ".git"), "marker only"); break;
        }
        Assert.Null(await scanner.ObserveCpythonCacheLeafAsync(scan, hit));
        if (change == "source-link")
            Assert.True(File.GetAttributes(Source).HasFlag(FileAttributes.ReparsePoint));
        AssertIntact(change == "source-link" ? Source + ".saved" : Source);
    }

    private static void ReplaceWithLink(string path)
    {
        var previous = path + ".saved";
        File.Move(path, previous);
        File.CreateSymbolicLink(path, previous);
    }

    private (DetectionCatalogStore Store, CatalogSnapshot Snapshot, WindowsScanner Scanner, string Changed) SavePolicy(
        string fileName)
    {
        var preferences = Path.Combine(Root, "Preferences");
        var settings = Path.Combine(preferences, "settings.json");
        Write(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(preferences);
        var snapshot = Assert.IsType<CatalogSnapshot>(store.Save(store.Open().Snapshot!, Catalog()).Snapshot);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings), new TestClock(Now));
        return (store, snapshot, scanner, Path.Combine(preferences, fileName));
    }

    private string[] Hashes(string changed) => new[] { Source, Cache, Peer, changed }
        .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();

    private async Task<(ManualScanPlan Plan, ScanResult Scan, CleanItem Hit)> Scan(WindowsScanner scanner,
        DetectionCatalog? catalog = null, string[]? selections = null)
    {
        var prepared = await scanner.PrepareCatalogManualAsync(
            new(CleanMode.AiDev, ManualScopeKind.Folders, selections ?? [Project]), catalog ?? Catalog());
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan);
        var scan = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var hit = Assert.Single(scan.Items);
        Assert.Equal(SkipReason.CustomRuleInspection, hit.InspectionReason);
        return (plan, scan, hit);
    }

    private void Seed()
    {
        Write(Source, SourceText);
        Write(Cache, CacheText);
        Write(Peer, "peer");
    }

    private void AssertIntact(string? sourceFile = null)
    {
        Assert.Equal(SourceText.Length, new FileInfo(sourceFile ?? Source).Length);
        Assert.Equal(CacheText, File.ReadAllText(Cache));
        Assert.Equal("peer", File.ReadAllText(Peer));
    }
}

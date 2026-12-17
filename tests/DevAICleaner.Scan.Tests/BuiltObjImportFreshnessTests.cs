using System.Diagnostics;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("settings")]
    [InlineData("catalog")]
    public async Task MR35Independent_LateSavedProtectionIsNotIgnored(string source)
    {
        var project = Path.Combine(Root, "project");
        var leaf = SeedImport(project);
        var preferences = Path.Combine(Root, "preferences", "settings.json");
        Write(preferences, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], preferences), new TestClock(Now));
        var store = new DetectionCatalogStore(Path.GetDirectoryName(preferences)!);
        var entry = source == "catalog" ? Assert.IsType<CatalogSnapshot>(store.Open().Snapshot) : null;
        var plan = await CurrentPlan();
        var original = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(leaf, Assert.Single(ImportPaths(original)));
        var edited = false;
        var report = await scanner.ScanManualProjectFoldersAsync(plan, progress: new InlineProgress(progress =>
        {
            if (edited || progress.Totals.EntriesVisited != original.Scan.EntriesVisited)
                return;
            if (entry is null)
                Write(preferences, JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { leaf }
                }));
            else
                Assert.Equal(CatalogStatus.Ready, store.Save(entry, entry.Catalog.WithAdditionalProtectedPaths([leaf])).Status);
            edited = true;
        }));
        Assert.True(edited, "Did not edit preferences during the scan.");
        if (entry is null)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(preferences));
            Assert.Contains(leaf, json.RootElement.GetProperty("protectedPaths").EnumerateArray().Select(value => value.GetString()));
        }
        else
            Assert.Equal(leaf, Assert.Single(Assert.IsType<CatalogSnapshot>(store.Open().Snapshot).Catalog.AdditionalProtectedPaths));
        Assert.Equal(GlobalUsingsSha256, HashFile(leaf));
        var fresh = await scanner.ScanManualProjectFoldersAsync(await CurrentPlan());
        Assert.Empty(ImportPaths(fresh));
        AssertSameFlatScan(original.Scan, report.Scan);
        Assert.Empty(ImportPaths(report));

        async Task<ManualScanPlan> CurrentPlan()
        {
            if (entry is null)
                return await Prepare(scanner, project);
            var snapshot = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            var preparation = await scanner.PrepareCatalogManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]),
                snapshot.Catalog);
            Assert.Equal(ScanStatus.Complete, preparation.Status);
            return Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MR35Independent_LateSavedProtectionIsNotIgnoredAtFinalCheck(bool addProtection)
    {
        var project = Path.Combine(Root, "project");
        var leaf = SeedImport(project);
        var preferences = Path.Combine(Root, "preferences", "settings.json");
        const string initial = """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""";
        Write(preferences, initial);
        var replacement = addProtection
            ? JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { leaf } })
            : initial + "\r\n"; // Equivalent policy, different exact saved revision.
        var boundary = 0;
        var changed = false;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (changed || !frames.Contains("InspectBuiltObjImports") || frames.Contains("ReadBuiltObjImports") ||
                ++boundary != 2)
                return;
            Write(preferences, replacement);
            changed = true;
        });
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], preferences), clock);
        var plan = await Prepare(scanner, project);
        var unchanged = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(leaf, Assert.Single(ImportPaths(unchanged)));

        clock.Enabled = true;
        var report = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.True(changed, $"Saw only {boundary} optional project boundaries.");
        Assert.Equal(replacement, File.ReadAllText(preferences));
        Assert.Equal(GlobalUsingsSha256, HashFile(leaf));
        var fresh = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, project));
        Assert.Equal(addProtection ? [] : new[] { leaf }, ImportPaths(fresh));
        AssertSameFlatScan(unchanged.Scan, report.Scan);
        Assert.Empty(ImportPaths(report));
    }

    [Fact]
    public async Task MR35Independent_EarlierMatchMustSurviveLaterProjectBeforePublication()
    {
        var alpha = Path.Combine(Root, "left", "project");
        var bravo = Path.Combine(Root, "right", "project");
        var earlier = SeedImport(alpha);
        var later = SeedImport(bravo);
        var changed = false;
        var boundary = 0;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (changed || !frames.Contains("InspectBuiltObjImports") || frames.Contains("ReadBuiltObjImports") ||
                ++boundary != 2)
                return;
            // The first project's proof and its handles have been released. No mock filesystem.
            File.WriteAllText(earlier, "distinct newly arrived contents");
            changed = true;
        });
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, alpha, bravo);
        Assert.Equal([earlier, later], ImportPaths(await scanner.ScanManualProjectFoldersAsync(plan)));
        clock.Enabled = true;
        var report = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Empty(report.ProjectFolders);
        Assert.True(changed, $"Saw only {boundary} optional project boundaries.");
        Assert.Equal("distinct newly arrived contents", File.ReadAllText(earlier));
        Assert.Equal(GlobalUsingsSha256, HashFile(later));
        Assert.Equal(later, Assert.Single(ImportPaths(await scanner.ScanManualProjectFoldersAsync(plan))));
        Assert.Equal([later], ImportPaths(report));
    }

    private static string[] ImportPaths(ManualProjectScanResult report)
    {
        Assert.All(report.BuiltObjImports, proof => Assert.Equal(GlobalUsingsSha256, proof.Sha256));
        return [.. report.BuiltObjImports.Select(proof => proof.FullPath).Order(StringComparer.Ordinal)];
    }

    private static string SeedImport(string project)
    {
        Write(Path.Combine(project, "Own.csproj"), CompilerProfileMarker);
        var leaf = Path.Combine(project, "obj", "Debug", "net10.0", "Own.GlobalUsings.g.cs");
        Write(leaf, string.Join("\r\n", new[] { "// <auto-generated/>", "global using System;",
            "global using System.Collections.Generic;", "global using System.IO;", "global using System.Linq;",
            "global using System.Net.Http;", "global using System.Threading;", "global using System.Threading.Tasks;", "" }));
        Assert.Equal(GlobalUsingsSha256, HashFile(leaf));
        return leaf;
    }

    private sealed class ImportBoundaryClock(Action<string[]> checkpoint) : TimeProvider
    {
        internal bool Enabled { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp()
        {
            if (Enabled)
                checkpoint([.. new StackTrace().GetFrames().Select(frame => frame.GetMethod()?.Name ?? "")]);
            return 0;
        }
    }
}

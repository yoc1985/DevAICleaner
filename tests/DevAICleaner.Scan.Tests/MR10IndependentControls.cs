using System.Security.Cryptography;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private const string IndependentMarker = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <LangVersion>14.0</LangVersion>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    [Fact]
    public async Task MR10IndependentControls_NewProfileCannotEraseLegacyDiagnosticAtEntryLimit()
    {
        var (added, addedProject, _) = await PrepareIndependentProject("alpha", compiler: true);
        await CompileIndependent(addedProject, "Debug");
        await CompileIndependent(addedProject, "Release");
        var (legacy, legacyProject, _) = await PrepareIndependentProject("bravo", compiler: false);
        await CompileIndependent(legacyProject, "Release");
        var scanner = Scanner();
        var unlimited = await Prepare(scanner, added, legacy);
        var leaf = Path.Combine(legacy, "bin", "Release", "net10.0");
        var ordinary = await scanner.ScanManualProjectFoldersAsync(unlimited);
        Assert.Contains(ordinary.ProjectFolders, e => e.FullPath == leaf);
        var flat = await scanner.ScanManualAsync(unlimited);
        Assert.Equal(ScanStatus.Complete, flat.Status);
        // One legacy configuration needs eight supplemental entries: configuration,
        // TFM and three leaves, then recheck the three leaves. Leave one entry spare.
        var limits = new ScanLimits(flat.EntriesVisited + 9, ScanLimits.Default.MaxCandidates, ScanLimits.Default.MaxElapsed);
        var scope = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [added, legacy], limits: limits));
        Assert.Equal(ScanStatus.Complete, scope.Status);
        var before = Tree(added).Concat(Tree(legacy)).ToArray();
        var report = await scanner.ScanManualProjectFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(scope.Plan));
        Assert.Equal(flat.Status, report.Scan.Status);
        Assert.Equal(flat.Items.Select(e => e.FullPath), report.Scan.Items.Select(e => e.FullPath));
        Assert.Equal(before, Tree(added).Concat(Tree(legacy)));
        Assert.True(report.ProjectFolders.OfType<DotnetBuildFolderObservation>().Any(e => e.FullPath == leaf),
            $"Entry cap {limits.MaxEntries}, flat entries {flat.EntriesVisited}; expected {leaf}. " +
            $"Actual folders: [{string.Join(", ", report.ProjectFolders.Select(e => e.FullPath))}]. " +
            $"Build omissions: [{string.Join(", ", report.BuildOmissions.OrderBy(e => e.Key))}].");
    }

    private async Task<(string Home, string Project, string Obj)> PrepareIndependentProject(string name, bool compiler)
    {
        var home = Path.Combine(Root, name);
        var (project, obj) = CreateProject(home);
        if (compiler)
            Write(project, IndependentMarker);
        Write(Path.Combine(home, "OwnedFixture.cs"), compiler
            ? "public sealed class OwnedFixture { public List<string>? Values { get; set; } }"
            : "public sealed class OwnedFixture { public int Value => 23; }");
        var git = Path.Combine(home, ".git");
        foreach (var dir in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, dir));
        Write(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Write(Path.Combine(git, "refs", "heads", "main"), StoreAdmissionCommit(git, StoreAdmissionObject(git, "tree", [])) + "\n");
        byte[] emptyIndex = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        File.WriteAllBytes(Path.Combine(git, "index"), [.. emptyIndex, .. SHA1.HashData(emptyIndex)]);
        await RestoreOffline(project);
        return (home, project, obj);
    }

    private async Task CompileIndependent(string project, string configuration)
    {
        var result = await RunFixtureDotnet(["build", project, "--configuration", configuration, "--no-restore",
            "--disable-build-servers", .. NoDirectoryImports]);
        Assert.True(result.ExitCode == 0, $"Offline build exit {result.ExitCode}: {result.Output}{result.Errors}");
    }
}

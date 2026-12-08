using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class DevelopmentTests : Fixture
{
    [Fact]
    public async Task ManualFolderReportKeepsExactPathsWithoutChangingFileObservationsOrApplyingAnAgeCutoff()
    {
        var selectedRoot = Path.Combine(Root, "selected");
        var (_, recent) = Project(Path.Combine(selectedRoot, "recent"));
        var (_, old) = Project(Path.Combine(selectedRoot, "old"));
        Project(Path.Combine(Root, "outside"));
        File.SetLastWriteTimeUtc(recent, Now.UtcDateTime);
        File.SetLastWriteTimeUtc(old, Now.UtcDateTime.AddYears(-1));

        var scanner = Scanner();
        var plan = await Prepare(scanner, selectedRoot);
        var unscopedFiles = await scanner.ScanAsync(Development(selectedRoot));
        var manualFiles = await scanner.ScanManualAsync(plan);
        var report = await scanner.ScanManualProjectFoldersAsync(plan);

        Assert.Equal(ScanStatus.Complete, report.Scan.Status);
        Assert.Equal(new[] { old, recent }, report.Scan.Items.Select(item => item.FullPath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(new[] { Path.GetDirectoryName(old), Path.GetDirectoryName(recent) },
            report.ProjectFolders.Select(folder => folder.FullPath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.All(report.ProjectFolders, folder => Assert.Equal(selectedRoot, folder.SearchRoot));
        foreach (var baseline in new[] { unscopedFiles, manualFiles })
        {
            Assert.Equal(baseline.Status, report.Scan.Status);
            Assert.Equal(baseline.Omissions.OrderBy(entry => entry.Key), report.Scan.Omissions.OrderBy(entry => entry.Key));
            Assert.Equal(baseline.EntriesVisited, report.Scan.EntriesVisited);
            Assert.Equal(baseline.EstimatedBytes, report.Scan.EstimatedBytes);
            Assert.Equal(DescribeFiles(baseline), DescribeFiles(report.Scan));
        }

        static object[] DescribeFiles(ScanResult scan) => scan.Items.OrderBy(item => item.FullPath, StringComparer.Ordinal)
            .Select(item => (object)(item.FullPath, item.Kind, item.IsDirectory, item.InspectionReason,
                item.Identity, item.Rule.Id, item.EstimatedBytes, item.LastWriteTimeUtc, item.RecyclingAvailable)).ToArray();
    }

    [Theory]
    [InlineData("nested", SkipReason.UnclassifiedArtifact)]
    [InlineData("protected", SkipReason.ProtectedPath)]
    [InlineData("invalid", SkipReason.UnclassifiedArtifact)]
    [InlineData("selected-leaf", SkipReason.MissingProjectContext)]
    [InlineData("tracked", SkipReason.TrackedByGit)]
    [InlineData("limited", SkipReason.EntryLimit)]
    public async Task IncompleteOrUnrecognizedObjCutCannotProduceAFolderResult(string variant, SkipReason reason)
    {
        var (_, assets) = Project(Root);
        var obj = Path.GetDirectoryName(assets)!;
        if (variant == "nested")
            Write(Path.Combine(obj, "nested", "data.txt"), "not generated");
        if (variant == "invalid")
            Write(assets, "{}");
        if (variant == "tracked")
            Index(Root, "obj/project.assets.json");
        var scanner = variant == "protected" ? Scanner(assets) : Scanner();
        var limits = variant == "limited" ? new ScanLimits(3, 10, TimeSpan.FromSeconds(15)) : null;
        var plan = await Prepare(scanner, variant == "selected-leaf" ? obj : Root, limits);
        var report = await scanner.ScanManualProjectFoldersAsync(plan);

        Assert.Empty(report.ProjectFolders);
        Assert.Empty(report.Scan.Items);
        Assert.Contains(reason, report.Scan.Omissions.Keys);
    }

    [Fact]
    public async Task ReplacedPreparedRootAndCancelledReportDoNotProduceFolderResults()
    {
        var selected = Path.Combine(Root, "selected");
        Project(selected);
        var scanner = Scanner();
        var plan = await Prepare(scanner, selected);
        var cancelled = await scanner.ScanManualProjectFoldersAsync(plan, new CancellationToken(canceled: true));
        Assert.Equal(ScanStatus.Cancelled, cancelled.Scan.Status);
        Assert.Empty(cancelled.ProjectFolders);

        Directory.Move(selected, selected + "-original");
        Project(selected);
        var stale = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(ScanStatus.Partial, stale.Scan.Status);
        Assert.Empty(stale.ProjectFolders);
        Assert.Contains(SkipReason.ObjectChanged, stale.Scan.Omissions.Keys);
    }

    [Fact]
    public async Task RootRecheckDropsOnlyTheFolderResultsForTheReplacedRoot()
    {
        var first = Path.Combine(Root, "first");
        var second = Path.Combine(Root, "other");
        Project(first);
        var (_, remaining) = Project(second);
        var scanner = Scanner();
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [first, second]));
        Assert.Equal(ScanStatus.Complete, preparation.Status);
        var changed = false;
        var report = await scanner.ScanManualProjectFoldersAsync(preparation.Plan!, progress: new InlineProgress(progress =>
        {
            if (progress.Selection != second || changed)
                return;
            changed = true;
            Directory.Move(first, first + "-original");
            Project(first);
        }));

        Assert.True(changed);
        Assert.Equal(ScanStatus.Partial, report.Scan.Status);
        Assert.Contains(SkipReason.ObjectChanged, report.Scan.Omissions.Keys);
        Assert.Equal(remaining, Assert.Single(report.Scan.Items).FullPath);
        Assert.Equal(new DotnetRestoreFolderObservation(Path.GetDirectoryName(remaining)!, second), Assert.Single(report.ProjectFolders));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("replace")]
    [InlineData("edit")]
    public async Task EarlierObservedObjMustStillMatchWhenAnotherRootFinishes(string change)
    {
        var first = Path.Combine(Root, "alpha");
        var second = Path.Combine(Root, "bravo");
        var (_, assets) = Project(first);
        var (_, otherAssets) = Project(second);
        var obj = Path.GetDirectoryName(assets)!;
        var otherObj = Path.GetDirectoryName(otherAssets)!;
        var hash = SHA256.HashData(File.ReadAllBytes(otherAssets));
        var scanner = Scanner();
        var setup = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [first, second]));
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        Assert.Equal(2, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.Length);

        var changed = false;
        var result = await scanner.ScanManualProjectFoldersAsync(plan, progress: new InlineProgress(progress =>
        {
            if (changed || progress.Selection != second || progress.Totals.CandidatesFound < 1)
                return;
            changed = true;
            if (change == "edit")
                File.AppendAllText(assets, "\n");
            else
            {
                if (change == "replace")
                {
                    Directory.Move(obj, Path.Combine(Root, "previous-obj"));
                    Directory.CreateDirectory(obj);
                }
                Write(Path.Combine(obj, "workspace-notes.txt"), "not generated");
            }
        }));

        Assert.True(changed);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(otherAssets)));
        Assert.Equal(new DotnetRestoreFolderObservation(otherObj, second), Assert.Single(result.ProjectFolders));
    }

    private sealed class InlineProgress(Action<ManualScanProgress> report) : IProgress<ManualScanProgress>
    {
        public void Report(ManualScanProgress value) => report(value);
    }

    private static async Task<ManualScanPlan> Prepare(WindowsScanner scanner, string folder, ScanLimits? limits = null)
    {
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [folder], limits: limits));
        Assert.Equal(ScanStatus.Complete, preparation.Status);
        return Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
    }

    [Fact]
    public async Task RecognizesTransitionalRestoreFilesInContiguousSdkProject()
    {
        var (project, assets) = Project(Root);
        Write(Path.Combine(Root, "obj", "project.nuget.cache"),
            $$"""{"version":2,"dgSpecHash":"AAAAAAAAAAA=","success":true,"projectFilePath":{{JsonSerializer.Serialize(project)}},"expectedPackageFiles":[],"logs":[]}""");

        var result = await Scanner().ScanAsync(Development(Root));
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(2, result.Items.Length);
        Assert.Contains(result.Items, i => i.FullPath == assets);
        Assert.All(result.Items, item =>
        {
            Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
            Assert.Equal(SkipReason.ArtifactProvenanceUnverified, item.InspectionReason);
            Assert.False(item.RecyclingAvailable);
        });
        Assert.Equal(result.Items.Sum(i => i.EstimatedBytes), result.EstimatedBytes);
    }

    [Fact]
    public async Task RecognizesCurrentNuGetRestoreSetWithoutRunningBuildCode()
    {
        var (project, assets) = Project(Root, version: 4);
        var obj = Path.GetDirectoryName(assets)! + "\\";
        var scanner = Scanner();
        var request = Development(Root);
        Assert.Single((await scanner.ScanAsync(request)).Items);
        Write(Path.Combine(obj, "project.nuget.cache"),
            $$"""{"version":2,"dgSpecHash":"AAAAAAAAAAA=","success":true,"projectFilePath":{{JsonSerializer.Serialize(project)}},"expectedPackageFiles":[],"logs":[]}""");
        Assert.Equal(2, (await scanner.ScanAsync(request)).Items.Length);
        Write(Path.Combine(obj, "Sample.csproj.nuget.dgspec.json"), JsonSerializer.Serialize(new
        {
            format = 1,
            restore = new Dictionary<string, object> { [project] = new { } },
            projects = new Dictionary<string, object>
            {
                [project] = SdkRestoreRecord(project, obj)
            }
        }));
        Assert.Equal(3, (await scanner.ScanAsync(request)).Items.Length);
        Write(Path.Combine(obj, "Sample.csproj.nuget.g.props"), """
            <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
                <RestoreSuccess Condition=" '$(RestoreSuccess)' == '' ">True</RestoreSuccess>
                <RestoreTool Condition=" '$(RestoreTool)' == '' ">NuGet</RestoreTool>
                <ProjectAssetsFile Condition=" '$(ProjectAssetsFile)' == '' ">$(MSBuildThisFileDirectory)project.assets.json</ProjectAssetsFile>
                <NuGetPackageRoot Condition=" '$(NuGetPackageRoot)' == '' ">$(UserProfile)\.nuget\packages\</NuGetPackageRoot>
                <NuGetPackageFolders Condition=" '$(NuGetPackageFolders)' == '' ">D:\synthetic\packages\</NuGetPackageFolders>
                <NuGetProjectStyle Condition=" '$(NuGetProjectStyle)' == '' ">PackageReference</NuGetProjectStyle>
                <NuGetToolVersion Condition=" '$(NuGetToolVersion)' == '' ">7.0.0</NuGetToolVersion>
              </PropertyGroup>
              <ItemGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
                <SourceRoot Include="D:\synthetic\packages\" />
              </ItemGroup>
            </Project>
            """);
        Assert.Equal(4, (await scanner.ScanAsync(request)).Items.Length);
        var targets = Path.Combine(obj, "Sample.csproj.nuget.g.targets");
        Write(targets, """<Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003" />""");

        var result = await scanner.ScanAsync(request);
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(5, result.Items.Length);
        Assert.All(result.Items, item => Assert.Equal(CandidateKind.InspectionOnly, item.Kind));

        Write(targets, """
            <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                <ImportGroup><Import Project="D:\ungranted\unknown.targets" /></ImportGroup>
            </Project>
            """);
        var suspicious = await scanner.ScanAsync(request);
        Assert.Empty(suspicious.Items);
        Assert.Equal(1, suspicious.Omissions[SkipReason.UnclassifiedArtifact]);
    }

    [Fact]
    public async Task SelectingOnlyObjCannotUseAProjectMarkerOutsideTheGrant()
    {
        var (_, assets) = Project(Root);
        var result = await Scanner().ScanAsync(Development(Path.GetDirectoryName(assets)!));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.MissingProjectContext]);
    }

    [Fact]
    public async Task NoncontiguousOrUnverifiedProjectMarkerIsInsufficient()
    {
        var child = Path.Combine(Root, "child");
        var (marker, _) = Project(child);
        File.Move(marker, Path.Combine(Root, Path.GetFileName(marker)));
        var scanner = Scanner();
        var missing = await scanner.ScanAsync(Development(Root));
        Assert.Empty(missing.Items);
        Assert.Equal(1, missing.Omissions[SkipReason.MissingProjectContext]);
        Write(marker, """<!DOCTYPE Project [<!ENTITY x SYSTEM "file:///never-read">]><Project Sdk="Microsoft.NET.Sdk">&x;</Project>""");
        var malformed = await scanner.ScanAsync(Development(Root));
        Assert.Empty(malformed.Items);
        Assert.Equal(1, malformed.Omissions[SkipReason.MissingProjectContext]);
    }

    [Fact]
    public async Task RecognizedFilenameWithWrongContentsDoesNotQualify()
    {
        var (_, assets) = Project(Root);
        Write(assets, """{"privateData":"not an intermediate"}""");
        var result = await Scanner().ScanAsync(Development(Root));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.UnclassifiedArtifact]);
    }

    [Fact]
    public async Task UnclassifiedIgnoredFileBlocksTheWholeObjTree()
    {
        Project(Root);
        Write(Path.Combine(Root, ".gitignore"), "obj/\n");
        Index(Root);
        Write(Path.Combine(Root, "obj", "my-data.txt"), "not generated");
        var result = await Scanner().ScanAsync(Development(Root));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.UnclassifiedArtifact]);
    }

    [Fact]
    public async Task TrackedRecognizedArtifactBlocksTheWholeObjTree()
    {
        Project(Root);
        Index(Root, "obj/project.assets.json");
        var result = await Scanner().ScanAsync(Development(Root));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.TrackedByGit]);
    }

    [Fact]
    public async Task NonmembershipInAValidIndexIsNotProofOfEligibility()
    {
        Project(Root);
        Index(Root);
        var result = await Scanner().ScanAsync(Development(Root));
        var item = Assert.Single(result.Items);
        Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
        Assert.Equal(SkipReason.GitUnverified, item.InspectionReason);
        Assert.False((await Scanner().RevalidateAsync(Development(Root), item)).IsCurrent);
    }

    [Fact]
    public async Task UnreadableOrInvalidIndexIsNotAnEmptyIndex()
    {
        Project(Root);
        var index = Index(Root);
        File.WriteAllText(index, "invalid index");
        var scanner = Scanner();
        var invalid = await scanner.ScanAsync(Development(Root));
        Assert.Empty(invalid.Items);
        Assert.True(invalid.Omissions.ContainsKey(SkipReason.GitUnverified));

        Index(Root);
        using var blocker = File.Open(index, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var locked = await scanner.ScanAsync(Development(Root));
        Assert.Empty(locked.Items);
        Assert.True(locked.Omissions.ContainsKey(SkipReason.GitUnverified));
    }

    [Fact]
    public async Task GitFileAndNestedRepositoryAreNotEntered()
    {
        var worktree = Path.Combine(Root, "worktree");
        Project(worktree);
        Write(Path.Combine(worktree, ".git"), @"gitdir: Z:\ungranted\no");
        Assert.Equal(1, (await Scanner().ScanAsync(Development(worktree))).Omissions[SkipReason.GitUnverified]);

        Index(Root);
        var nested = Path.Combine(Root, "nested");
        Project(nested);
        Index(nested);
        var result = await Scanner().ScanAsync(Development(Root, nested));
        Assert.Empty(result.Items);
        Assert.Equal(2, result.Omissions[SkipReason.NestedRepository]);
    }

    [Fact]
    public async Task GitMetadataAndUnknownRepositoryParentsAreOutOfScope()
    {
        Index(Root);
        var inside = Path.Combine(Root, "inside");
        Project(inside);
        var scanner = Scanner();
        var result = await scanner.ScanAsync(Development(Path.Combine(Root, ".git"), inside));
        Assert.Empty(result.Items);
        Assert.Equal(0, result.EntriesVisited);
        Assert.Equal(1, result.Omissions[SkipReason.GitMetadata]);
        Assert.Equal(1, result.Omissions[SkipReason.GitUnverified]);
        Assert.Equal(ScanStatus.Partial, result.Status);
    }

    [Fact]
    public async Task InspectionIsNotCurrentAndAnUnclassifiedSiblingStillSuppressesTheWholeTree()
    {
        var (_, assets) = Project(Root);
        var scanner = Scanner();
        var request = Development(Root);
        var item = Assert.Single((await scanner.ScanAsync(request)).Items);
        var unchanged = await scanner.RevalidateAsync(request, item);
        Assert.False(unchanged.IsCurrent);
        Assert.Equal(SkipReason.ArtifactProvenanceUnverified, unchanged.Reason);
        Write(Path.Combine(Path.GetDirectoryName(assets)!, "extra.py"), "extra");
        Assert.False((await scanner.RevalidateAsync(request, item)).IsCurrent);
        var rescanned = await scanner.ScanAsync(request);
        Assert.Empty(rescanned.Items);
        Assert.Equal(1, rescanned.Omissions[SkipReason.UnclassifiedArtifact]);
    }

    private static (string Project, string Assets) Project(string directory, int version = 3)
    {
        var project = Path.Combine(directory, "Sample.csproj");
        Write(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var assets = Path.Combine(directory, "obj", "project.assets.json");
        Write(assets, JsonSerializer.Serialize(new
        {
            version, targets = new Dictionary<string, object> { ["net10.0"] = new { } },
            libraries = new { },
            projectFileDependencyGroups = new Dictionary<string, string[]> { ["net10.0"] = [] },
            packageFolders = new Dictionary<string, object> { [@"D:\synthetic\packages\"] = new { } },
            project = SdkRestoreRecord(project, Path.GetDirectoryName(assets)! + "\\")
        }));
        return (project, assets);
    }

    private static object SdkRestoreRecord(string project, string obj) => new
    {
        version = "1.0.0",
        restore = new
        {
            projectUniqueName = project, projectPath = project, projectName = "Sample",
            projectStyle = "PackageReference", outputPath = obj, packagesPath = @"D:\synthetic\packages\",
            configFilePaths = new[] { @"D:\synthetic\NuGet.Config" },
            originalTargetFrameworks = new[] { "net10.0" },
            frameworks = new Dictionary<string, object>
            {
                ["net10.0"] = new { targetAlias = "net10.0", projectReferences = new { } }
            }
        },
        frameworks = new Dictionary<string, object>
        {
            ["net10.0"] = new
            {
                targetAlias = "net10.0",
                frameworkReferences = new Dictionary<string, object>
                {
                    ["Microsoft.NETCore.App"] = new { privateAssets = "all" }
                },
                runtimeIdentifierGraphPath = @"D:\synthetic\sdk\PortableRuntimeIdentifierGraph.json"
            }
        }
    };

    internal static string Index(string directory, string? tracked = null)
    {
        var git = Directory.CreateDirectory(Path.Combine(directory, ".git")).FullName;
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        var name = tracked is null ? [] : Encoding.UTF8.GetBytes(tracked);
        var entryLength = tracked is null ? 0 : (62 + name.Length + 8) & ~7;
        var data = new byte[12 + entryLength];
        "DIRC"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), 2);
        if (tracked is not null)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(36), 0x81A4);
            data.AsSpan(52, 20).Fill(42);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(72), (ushort)name.Length);
            name.CopyTo(data, 74);
        }
        var index = Path.Combine(git, "index");
        File.WriteAllBytes(index, [.. data, .. SHA1.HashData(data)]);
        return index;
    }
}

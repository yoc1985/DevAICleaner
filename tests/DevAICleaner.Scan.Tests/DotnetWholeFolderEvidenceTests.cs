using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Nodes;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    [InlineData("obj")]
    public async Task DotnetWholeFolderEvidenceTests_RegenerateExactOwnedTree(string name)
    {
        var (project, obj) = CreateProject();
        var source = Path.Combine(Root, "Library.cs");
        var marker = Path.Combine(Root, "keep.txt");
        var sibling = Path.Combine(Root, "bin", name == "Debug" ? "Release" : "Debug");
        var target = name == "obj" ? obj : Path.Combine(Root, "bin", name);
        var anotherProjectMarker = Path.Combine(Root, "neighbor", "Neighbor.csproj");
        Write(source, "public static class Library { public static int Value => 42; }");
        Write(marker, "Owned source-adjacent data.");
        Write(anotherProjectMarker, "Owned unrelated marker.");
        await RestoreOffline(project);
        var version = await RunFixtureDotnet(["--version"]);
        Assert.Equal(0, version.ExitCode);
        Assert.Equal("11.0.100", version.Output.Trim());

        if (name == "obj")
            Write(Path.Combine(sibling, "keep.txt"), "Owned bin sibling.");
        else
        {
            await BuildLibrary(project, Path.GetFileName(sibling));
            await BuildLibrary(project, name);
        }

        var expected = name == "obj"
            ? new[] { "Example.csproj.nuget.dgspec.json", "Example.csproj.nuget.g.props", "Example.csproj.nuget.g.targets",
                "project.assets.json", "project.nuget.cache" }
            : new[] { "net10.0\\", "net10.0\\Example.deps.json", "net10.0\\Example.dll", "net10.0\\Example.pdb" };
        var before = Tree(target);
        Assert.Equal(expected, before.Select(item => item.Path));
        var preserved = new[] { project, source, marker, anotherProjectMarker, Path.Combine(Root, "global.json"),
            Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, HashFile);
        var siblingBefore = Tree(sibling);

        // Exact synthetic root, with membership and payload types checked above; the only recursive removal is in this test.
        Directory.Delete(target, recursive: true);
        Assert.False(Path.Exists(target));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));
        if (name == "obj")
            await RestoreOffline(project);
        else
            await BuildLibrary(project, name);

        Assert.Equal(before, Tree(target));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "fixture-packages")));

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var evidence = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == target);
        Assert.Equal(name == "obj" ? DotnetCleanupFolderKind.RestoreObj : Enum.Parse<DotnetCleanupFolderKind>(name), evidence.Kind);
        Assert.Equal(Root, evidence.ProjectPath);
        Assert.Equal(Root, evidence.SearchRoot);
        Assert.Equal(HashFile(project), evidence.MarkerDigest);
        Assert.Equal(before.Prepend(("", null)), evidence.Entries.Select(item =>
            (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
        Assert.All(evidence.Entries, item => Assert.NotEqual(Guid.Empty, item.Identity.FileId));
        Assert.Equal(before, Tree(target));
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_MixedConfigRefusedButLegacyLeafAndSiblingSurvive()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        await BuildLibrary(project, "Release");
        var debug = Path.Combine(Root, "bin", "Debug");
        var release = Path.Combine(Root, "bin", "Release");
        var extra = Path.Combine(debug, "unknown-target", "keep.txt");
        Write(extra, "Owned data within the otherwise supported configuration root.");

        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var ordinary = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(new[] { Path.Combine(debug, "net10.0"), Path.Combine(release, "net10.0") },
            ordinary.ProjectFolders.OfType<DotnetBuildFolderObservation>().Select(x => x.FullPath).Order(StringComparer.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(obj, "Debug")));
        var evidence = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        Assert.Equal(release, Assert.Single(evidence).FullPath);
        Assert.Equal("Owned data within the otherwise supported configuration root.", File.ReadAllText(extra));
        Assert.Equal(ordinary.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());

        // The build leaf itself still looks valid; without its matching package-free restore set
        // it cannot demonstrate that no compile-time-only package influenced this layout.
        Directory.Move(obj, Path.Combine(Root, "saved-obj"));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(ordinary.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_RefusesAliasedLockedAndProtectedTrees()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var assets = Path.Combine(obj, "project.assets.json");
        var saved = Path.Combine(Root, "saved-assets.json");
        var digest = HashFile(assets);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan, new CancellationToken(canceled: true)));
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(await Prepare(scanner, obj)));

        var protectedScanner = Scanner(assets);
        Assert.Empty(await protectedScanner.InspectDotnetCleanupFoldersAsync(await Prepare(protectedScanner, Root)));

        using (File.Open(assets, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));

        File.Move(assets, saved);
        File.CreateSymbolicLink(assets, saved);
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(digest, HashFile(saved));
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_RestoreRejectsPartialWrongSdkAndStreams()
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        Assert.Equal(obj, Assert.Single(await Inspect()).FullPath);
        var stream = obj + ":fixture";
        File.WriteAllText(stream, "Owned stream.");
        Assert.Empty(await Inspect());
        Assert.Equal("Owned stream.", File.ReadAllText(stream));
        File.Delete(stream);

        var cache = Path.Combine(obj, "project.nuget.cache");
        var bytes = File.ReadAllBytes(cache);
        File.Delete(cache);
        Assert.Empty(await Inspect());
        Assert.Equal(4, (await scanner.ScanManualAsync(plan)).Items.Length);
        File.WriteAllBytes(cache, bytes);

        var assets = Path.Combine(obj, "project.assets.json");
        var graph = JsonNode.Parse(File.ReadAllText(assets))!;
        graph["project"]!["restore"]!["SdkAnalysisLevel"] = "10.0.100";
        File.WriteAllText(assets, graph.ToJsonString());
        Assert.Empty(await Inspect());
        Assert.Equal(5, (await scanner.ScanManualAsync(plan)).Items.Length);

        Task<ImmutableArray<DotnetCleanupFolderEvidence>> Inspect() =>
            scanner.InspectDotnetCleanupFoldersAsync(plan);
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_AncestorResponseRedirectsTheBuild()
    {
        var home = Path.Combine(Root, "selected");
        var (project, _) = CreateProject(home);
        Write(Path.Combine(home, "Code.cs"), "public sealed class Code { public int Value => 91; }");
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var target = Path.Combine(home, "bin", "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == target);

        Write(Path.Combine(Root, "Directory.Build.rsp"), "-p:BaseOutputPath=diverted/");
        var result = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        var original = Tree(target);
        var saved = Path.Combine(Root, "saved-debug");
        Directory.Move(target, saved);
        await BuildLibrary(project, "Debug");

        Assert.False(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(home, "diverted", "Debug", "net10.0", "Example.dll")));
        Assert.Equal(original, Tree(saved));
        Assert.Empty(result);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("replace")]
    [InlineData("edit")]
    public async Task DotnetWholeFolderEvidenceTests_ChangedEarlierTreeRetiresButSiblingSurvives(string change)
    {
        var (alpha, alphaObj) = CreateProject(Path.Combine(Root, "alpha"));
        var (bravo, bravoObj) = CreateProject(Path.Combine(Root, "bravo"));
        await RestoreOffline(alpha);
        await RestoreOffline(bravo);
        var savedSibling = Tree(bravoObj);
        var clock = new WholeFolderClock(() =>
        {
            if (change == "add")
                Write(Path.Combine(alphaObj, "owned.txt"), "Owned data from another process.");
            else if (change == "replace")
            {
                var previous = alphaObj + "-original";
                Directory.Move(alphaObj, previous);
                Directory.CreateDirectory(alphaObj);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(alphaObj, Path.GetFileName(file)));
            }
            else
            {
                var cache = Path.Combine(alphaObj, "project.nuget.cache");
                var written = File.GetLastWriteTimeUtc(cache);
                var bytes = File.ReadAllBytes(cache);
                bytes[^2] = bytes[^2] == (byte)' ' ? (byte)'\t' : (byte)' ';
                File.WriteAllBytes(cache, bytes);
                File.SetLastWriteTimeUtc(cache, written);
            }
        });
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, Path.GetDirectoryName(alpha)!, Path.GetDirectoryName(bravo)!);
        Assert.Equal(new[] { alphaObj, bravoObj }, (await scanner.InspectDotnetCleanupFoldersAsync(plan)).Select(x => x.FullPath));
        clock.Armed = true;

        var result = await scanner.InspectDotnetCleanupFoldersAsync(plan);

        Assert.True(clock.Fired);
        Assert.Equal(bravoObj, Assert.Single(result).FullPath);
        Assert.Equal(savedSibling, Tree(bravoObj));
    }

    private sealed class WholeFolderClock(Action mutate, string reading = "ReadWholeDotnetFolder") : TimeProvider
    {
        private bool visitedTree;
        internal bool Armed { get; set; }
        internal bool Fired { get; private set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp()
        {
            if (Armed && !Fired)
            {
                var frames = new StackTrace().GetFrames().Select(frame => frame.GetMethod()?.Name).ToArray();
                if (frames.Contains("InspectWholeDotnetFolders"))
                {
                    if (frames.Contains(reading))
                        visitedTree = true;
                    else if (visitedTree)
                    {
                        Fired = true;
                        mutate();
                    }
                }
            }
            return 0;
        }
    }

    [Theory]
    [InlineData("bin", "Debug")]
    [InlineData("bin", "Release")]
    [InlineData("bin", "Debug", "Release")]
    [InlineData("obj", "Debug", "Release")]
    public async Task DotnetWholeFolderEvidenceTests_RebuildsWholeOwnedRoot(string name, params string[] configurations)
    {
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        var bin = Path.Combine(home, "bin");
        var target = name == "obj" ? obj : bin;
        var sibling = name == "obj" ? bin : obj;
        var sentinel = Path.Combine(Root, "keep.txt");
        Write(sentinel, "Owned data outside both output roots.");
        await RestoreOffline(project);
        foreach (var configuration in configurations)
            await BuildLibrary(project, configuration);

        var expected = Tree(target);
        var siblingBefore = Tree(sibling);
        var preserved = new[] { project, Path.Combine(home, "Library.cs"), sentinel,
            Path.Combine(Root, "global.json"), Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, HashFile);
        Assert.All(configurations, configuration => Assert.Contains(expected, row => row.Path.StartsWith(configuration + "\\", StringComparison.Ordinal)));
        if (name == "obj")
        {
            Assert.Contains(expected, row => row.Path == "project.assets.json");
            Assert.Contains(expected, row => row.Path == @"Debug\net10.0\ref\Example.dll");
        }

        var previous = Path.Combine(Root, "saved-" + name);
        Directory.Move(target, previous);
        Assert.False(Directory.Exists(target));
        Assert.Equal(expected, Tree(previous));
        Assert.Equal(siblingBefore, Tree(sibling));
        if (name == "obj")
            await RestoreOffline(project);
        foreach (var configuration in configurations)
            await BuildLibrary(project, configuration);

        Assert.Equal(expected, Tree(target));
        Assert.Equal(expected, Tree(previous));
        Assert.Equal(siblingBefore, Tree(sibling));
        Assert.All(preserved, item => Assert.Equal(item.Value, HashFile(item.Key)));

        foreach (var configuration in configurations)
            File.SetLastWriteTimeUtc(Path.Combine(bin, configuration, "net10.0", "Example.dll"),
                configuration == "Debug" ? Now.UtcDateTime.AddYears(-1) : Now.UtcDateTime.AddDays(1));

        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        Assert.All(configurations, configuration => Assert.Single(findings, item => item.FullPath == Path.Combine(bin, configuration)));
        if (name == "obj")
        {
            // Rebuilding this owned fixture is not a content validator for a discovered built obj.
            Assert.DoesNotContain(findings, item => item.FullPath == obj);
        }
        else
        {
            var wholeBin = Assert.Single(findings, item => item.FullPath == bin);
            Assert.Equal(DotnetCleanupFolderKind.Bin, wholeBin.Kind);
            Assert.Equal(home, wholeBin.ProjectPath);
            Assert.Equal(home, wholeBin.SearchRoot);
            Assert.Equal(HashFile(project), wholeBin.MarkerDigest);
            Assert.Equal(expected.Prepend(("", null)), wholeBin.Entries.Select(item =>
                (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
            Assert.All(wholeBin.Entries, item => Assert.NotEqual(Guid.Empty, item.Identity.FileId));
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_WholeBinWithholdsAnyUnclassifiedOrProtectedChild()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var debug = Path.Combine(bin, "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var legacy = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Single(legacy.ProjectFolders.OfType<DotnetBuildFolderObservation>());
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        var extra = Path.Combine(bin, "keep.txt");
        Write(extra, "Owned file next to Debug.");
        await AssertOnlyDebug();
        Assert.Equal("Owned file next to Debug.", File.ReadAllText(extra));
        File.Delete(extra);

        var unknown = Directory.CreateDirectory(Path.Combine(bin, "Custom")).FullName;
        await AssertOnlyDebug();
        Assert.Empty(Directory.GetFileSystemEntries(unknown));
        Directory.Delete(unknown);

        var stream = bin + ":fixture";
        File.WriteAllText(stream, "Owned stream on bin.");
        Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal("Owned stream on bin.", File.ReadAllText(stream));
        File.Delete(stream);

        var emptyRelease = Directory.CreateDirectory(Path.Combine(bin, "Release")).FullName;
        await AssertOnlyDebug();
        Directory.Delete(emptyRelease);

        var outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        var sentinel = Path.Combine(outside, "keep.txt");
        Write(sentinel, "Owned data outside bin.");
        var alias = Path.Combine(bin, "Release");
        Directory.CreateSymbolicLink(alias, outside);
        await AssertOnlyDebug();
        Assert.Equal("Owned data outside bin.", File.ReadAllText(sentinel));
        Directory.Delete(alias);

        await BuildLibrary(project, "Release");
        var releaseDll = Path.Combine(bin, "Release", "net10.0", "Example.dll");
        var protectedScanner = Scanner(releaseDll);
        var protectedPlan = await Prepare(protectedScanner, Root);
        Assert.Equal(debug, Assert.Single(await protectedScanner.InspectDotnetCleanupFoldersAsync(protectedPlan)).FullPath);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        async Task AssertOnlyDebug()
        {
            Assert.Equal(debug, Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan)).FullPath);
            Assert.Equal(legacy.ProjectFolders, (await scanner.ScanManualProjectFoldersAsync(plan)).ProjectFolders.AsEnumerable());
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_WholeBinBudgetPreservesLegacyConfiguration()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Root);
        var report = await scanner.ScanManualProjectFoldersAsync(plan);
        var legacy = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan),
            item => item.Kind == DotnetCleanupFolderKind.Debug);

        // Find the first entry ceiling that allows the legacy-only configuration result.
        // A second candidate slot is enough to try whole bin, but must not take away the first.
        for (var entries = report.Scan.EntriesVisited; entries < report.Scan.EntriesVisited + 64; entries++)
        {
            if ((await InspectWithLimits(entries, extraCandidates: 1)).IsEmpty)
                continue;

            var extended = await InspectWithLimits(entries, extraCandidates: 2);
            Assert.True(legacy.Matches(Assert.Single(extended)));
            return;
        }
        Assert.Fail("No bounded entry ceiling completed the legacy configuration observation.");

        async Task<ImmutableArray<DotnetCleanupFolderEvidence>> InspectWithLimits(int entries, int extraCandidates)
        {
            var limits = new ScanLimits(entries, report.Scan.Items.Length + extraCandidates, ScanLimits.Default.MaxElapsed);
            var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
                [Root], limits: limits));
            return await scanner.InspectDotnetCleanupFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
        }
    }

    [Fact]
    public async Task DotnetWholeFolderEvidenceTests_ChangedBinMembershipBeforePublicationIsWithheld()
    {
        var (project, _) = CreateProject();
        await RestoreOffline(project);
        await BuildLibrary(project, "Debug");
        var bin = Path.Combine(Root, "bin");
        var extra = Path.Combine(bin, "Custom");
        var clock = new WholeFolderClock(() => Directory.CreateDirectory(extra), "ReadWholeBinFolder");
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, Root);
        Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);

        clock.Armed = true;
        Assert.DoesNotContain(await scanner.InspectDotnetCleanupFoldersAsync(plan), item => item.FullPath == bin);
        Assert.True(clock.Fired);
        Assert.True(Directory.Exists(extra));
    }

    private static (string Path, string? Digest)[] Tree(string root) => Directory
        .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path =>
        {
            var attributes = File.GetAttributes(path);
            Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint));
            var relative = Path.GetRelativePath(root, path);
            return attributes.HasFlag(FileAttributes.Directory) ? (relative + "\\", null) : (relative, HashFile(path));
        }).OrderBy(item => item.Item1, StringComparer.Ordinal).ToArray();
}

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("default-bin")]
    [InlineData("compiler-bin")]
    [InlineData("legacy-bin")]
    [InlineData("legacy-obj")]
    public Task MR08CompilerProfile_RebuildsWholeBinAndPreservesLegacyAdmission_MR45DefaultProfile(string profile) =>
        RebuildsWholeBinAndPreservesLegacyAdmission(profile);

    [Fact]
    public Task MR68NullableProfile_RebuildsWholeBinAndBindsSelectedSnapshot() =>
        RebuildsWholeBinAndPreservesLegacyAdmission("nullable-bin");

    [Fact]
    public Task MR72ImplicitProfile_RebuildsWholeBinAndBindsSelectedSnapshot() =>
        RebuildsWholeBinAndPreservesLegacyAdmission("implicit-bin");

    private async Task RebuildsWholeBinAndPreservesLegacyAdmission(string profile)
    {
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        var git = CreateAdmissionRepository(home);
        var source = Path.Combine(home, "Library.cs");
        var neighbor = Path.Combine(Root, "neighbor", "owned.txt");
        Write(neighbor, "Owned neighboring data.");
        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        var bin = Path.Combine(home, "bin");
        var isOptionalProfile = profile is "compiler-bin" or "default-bin" or "nullable-bin" or "implicit-bin";
        var target = profile == "legacy-obj" ? obj : bin;
        if (isOptionalProfile)
        {
            if (profile == "implicit-bin")
                await RestoreImplicitProfileFixture(project);
            else if (profile == "nullable-bin")
                await RestoreNullableProfileFixture(project);
            else
                await RestoreCompilerProfileFixture(project, defaultLanguage: profile == "default-bin");
            Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan)); // Even a restore-only obj is excluded.
        }
        else
        {
            Write(source, "public static class Library { public static int Value => 42; }");
            await RestoreOffline(project);
        }

        if (target == bin)
        {
            await BuildBoth();
            var before = Tree(bin);
            Assert.Equal(new[] { "Debug", "Release" }.SelectMany(configuration =>
                new[] { configuration + "\\", $@"{configuration}\net10.0\", $@"{configuration}\net10.0\Example.deps.json",
                    $@"{configuration}\net10.0\Example.dll", $@"{configuration}\net10.0\Example.pdb" }),
                before.Select(entry => entry.Path));
            var restore = Directory.GetFiles(obj).ToDictionary(path => path, HashFile);
            Assert.Equal(5, restore.Count);
            var preserved = new[] { project, source, neighbor, Path.Combine(Root, "NuGet.Config"),
                Path.Combine(Root, "global.json") }.ToDictionary(path => path, HashFile);
            var gitBefore = Tree(git);
            var saved = Path.Combine(Root, "first-bin");
            Directory.Move(bin, saved);
            Assert.False(Directory.Exists(bin));
            await BuildBoth();
            Assert.Equal(before, Tree(bin));
            Assert.Equal(before, Tree(saved));
            Assert.Equal(gitBefore, Tree(git));
            Assert.All(preserved.Concat(restore), file => Assert.Equal(file.Value, HashFile(file.Key)));

            if (profile is "default-bin" or "nullable-bin" or "implicit-bin")
            {
                // Isolate the marker gate: ask an established cohort to prove these exact
                // bytes without rebuilding them or changing any output.
                var (controlMarker, ownedMarker) = profile switch
                {
                    "implicit-bin" => (DefaultProfileMarker, ImplicitProfileMarker),
                    "nullable-bin" => (DefaultProfileMarker, NullableProfileMarker),
                    _ => (CompilerProfileMarker, DefaultProfileMarker)
                };
                Write(project, controlMarker);
                try
                {
                    var control = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
                    Assert.Equal(DotnetCleanupFolderKind.Bin, control.Kind);
                    Assert.Equal(bin, control.FullPath);
                    Assert.Equal(before.Prepend(("", null)), control.Entries.Select(item =>
                        (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
                }
                finally { Write(project, ownedMarker); }
                Assert.All(preserved.Concat(restore), file => Assert.Equal(file.Value, HashFile(file.Key)));
            }
        }

        var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        if (profile is "default-bin" or "nullable-bin" or "implicit-bin")
            Assert.True(findings.Any(item => item.FullPath == bin),
                "The exact, byte-identical offline Debug/Release corpus must qualify without changing the payload predicates.");
        var finding = Assert.Single(findings, item => item.FullPath == target);
        Assert.Equal(target == bin ? DotnetCleanupFolderKind.Bin : DotnetCleanupFolderKind.RestoreObj, finding.Kind);
        Assert.Equal(target == bin ? 11 : 6, finding.Entries.Length);
        Assert.Equal(HashFile(project), finding.MarkerDigest);
        Assert.Equal(Tree(target).Prepend(("", null)), finding.Entries.Select(item =>
            (item.Directory && item.RelativePath != "" ? item.RelativePath + "\\" : item.RelativePath, item.Sha256)));
        Assert.All(finding.Entries, entry => Assert.NotEqual(Guid.Empty, entry.Identity.FileId));
        if (isOptionalProfile)
            Assert.Equal(finding, Assert.Single(findings));
        else if (target == bin)
        {
            Assert.DoesNotContain(findings, item => item.FullPath == obj);
            foreach (var name in new[] { "Debug", "Release" })
            {
                var config = Assert.Single(findings, item => item.FullPath == Path.Combine(bin, name));
                Assert.Null(await scanner.ObserveProjectFolderAsync(plan, config, default));
            }
        }
        var snapshot = Assert.IsType<ProjectFolderSnapshot>(await scanner.ObserveProjectFolderAsync(plan, finding, default));
        Assert.True(finding.Matches(snapshot.Tree));
        Assert.Equal(Path.GetFileName(target), snapshot.Git.RepositoryRelativePath);
        Assert.True(snapshot.Matches(await scanner.ObserveProjectFolderAsync(plan, finding, default)));
        if (profile is "nullable-bin" or "implicit-bin")
        {
            var diagnostics = await scanner.ScanManualProjectFoldersAsync(plan);
            Assert.Equal(ScanStatus.Complete, diagnostics.Scan.Status);
            AssertPairedBuildDiagnostics(diagnostics.ProjectFolders, home);
            Assert.Empty(diagnostics.BuiltObjImports);
            Assert.Null(await scanner.ObserveProjectFolderAsync(plan, finding, new CancellationToken(canceled: true)));
        }
        if (profile == "implicit-bin")
        {
            Assert.All(MixedBudgetConfigurations, config =>
                Assert.Equal(GlobalUsingsSha256, HashFile(GlobalUsingsPath(obj, config))));
            foreach (var (kind, path) in new[]
            {
                (DotnetCleanupFolderKind.Debug, Path.Combine(bin, "Debug")),
                (DotnetCleanupFolderKind.Release, Path.Combine(bin, "Release")),
                (DotnetCleanupFolderKind.RestoreObj, obj)
            })
                Assert.Null(await scanner.ObserveProjectFolderAsync(plan, finding with { Kind = kind, FullPath = path }, default));
        }
        if (profile == "default-bin")
        {
            var diagnostics = await scanner.ScanManualProjectFoldersAsync(plan);
            Assert.Equal(new[] { "Debug", "Release" }.Select(config => Path.Combine(bin, config, "net10.0")),
                diagnostics.ProjectFolders.OfType<DotnetBuildFolderObservation>().Select(item => item.FullPath).Order(StringComparer.Ordinal));
            Assert.All(new[] { "Debug", "Release" }, config =>
                Assert.Equal(GlobalUsingsSha256, HashFile(GlobalUsingsPath(obj, config))));
            Assert.Empty(diagnostics.BuiltObjImports); // MR35 remains exact to the explicit compiler profile.
        }

        async Task BuildBoth()
        {
            await CompileIndependent(project, "Debug");
            await CompileIndependent(project, "Release");
        }
    }

    [Theory]
    [InlineData("ancestor")]
    [InlineData("unknown")]
    [InlineData("protected")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("marker")]
    [InlineData("settings")]
    [InlineData("scope")]
    public Task MR08CompilerProfile_RefusesFreshAdmissionAfterReviewDrift(string change) =>
        RefusesFreshAdmissionAfterReviewDrift(change, defaultLanguage: false);

    [Theory]
    [InlineData("ancestor")]
    [InlineData("unknown")]
    [InlineData("protected")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("marker")]
    [InlineData("settings")]
    [InlineData("scope")]
    [InlineData("missing-git")]
    public Task MR45DefaultProfile_RefusesFreshAdmissionAfterReviewDrift(string change) =>
        RefusesFreshAdmissionAfterReviewDrift(change, defaultLanguage: true);

    [Theory]
    [InlineData("ancestor")]
    [InlineData("unknown")]
    [InlineData("protected")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("marker")]
    [InlineData("replacement")]
    [InlineData("settings")]
    [InlineData("scope")]
    [InlineData("missing-git")]
    public Task MR68NullableProfile_RefusesFreshAdmissionAfterReviewDrift(string change) =>
        RefusesFreshAdmissionAfterReviewDrift(change, defaultLanguage: false, nullableOnly: true);

    [Theory]
    [InlineData("ancestor")]
    [InlineData("unknown")]
    [InlineData("protected")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("marker")]
    [InlineData("replacement")]
    [InlineData("restore-cache")]
    [InlineData("settings")]
    [InlineData("scope")]
    [InlineData("missing-git")]
    public Task MR72ImplicitProfile_RefusesFreshAdmissionAfterReviewDrift(string change) =>
        RefusesFreshAdmissionAfterReviewDrift(change, defaultLanguage: false, implicitOnly: true);

    private async Task RefusesFreshAdmissionAfterReviewDrift(string change, bool defaultLanguage,
        bool nullableOnly = false, bool implicitOnly = false)
    {
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        var git = change == "missing-git" ? null : CreateAdmissionRepository(home);
        var settings = Path.Combine(Root, "settings.json");
        var protectedOutput = Path.Combine(home, "bin", "Debug", "net10.0", "Example.dll");
        var bin = Path.Combine(home, "bin");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings));
        if (implicitOnly)
            await RestoreImplicitProfileFixture(project);
        else if (nullableOnly)
            await RestoreNullableProfileFixture(project);
        else
            await RestoreCompilerProfileFixture(project, defaultLanguage);
        var useIndependentBuild = defaultLanguage || nullableOnly || implicitOnly;
        if (useIndependentBuild)
        {
            await CompileIndependent(project, "Debug");
            if (change == "unknown")
                await CompileIndependent(project, "Release");
        }
        else
            await BuildLibrary(project, "Debug");
        var plan = await Prepare(scanner, home);
        var finding = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(bin, finding.FullPath);
        if (change != "missing-git")
            Assert.NotNull(await scanner.ObserveProjectFolderAsync(plan, finding, default));

        const string absent = "bin/notes.txt";
        Assert.False(File.Exists(Path.Combine(home, absent)));
        switch (change)
        {
            case "ancestor":
                Write(Path.Combine(Root, "Directory.Build.props"), "<Project />");
                break;
            case "unknown":
                Write(useIndependentBuild ? Path.Combine(bin, "Release", "net10.0", "unknown.txt")
                    : Path.Combine(bin, "unknown.txt"), "Owned data.");
                break;
            case "protected":
                var restricted = Scanner(protectedOutput);
                var restrictedPlan = await Prepare(restricted, home);
                Assert.Empty(await restricted.InspectDotnetCleanupFoldersAsync(restrictedPlan));
                // Use the effective, freshly read protection on the original scanner as well.
                Write(settings, System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { protectedOutput }
                }));
                break;
            case "index":
                WriteAdmissionIndex(git!, absent);
                break;
            case "head":
                var repo = Assert.IsType<string>(git);
                var blob = Convert.FromHexString(StoreAdmissionObject(repo, "blob", "Tracked but absent."u8));
                var subtree = StoreAdmissionObject(repo, "tree", [.. "100644 notes.txt\0"u8, .. blob]);
                var tree = StoreAdmissionObject(repo, "tree", [.. "40000 bin\0"u8, .. Convert.FromHexString(subtree)]);
                Write(Path.Combine(repo, "refs", "heads", "main"), StoreAdmissionCommit(repo, tree) + "\n");
                break;
            case "marker":
                // Still a supported marker after reordering, but not the reviewed bytes.
                var (swapped, marker) = implicitOnly ? ("<TargetFramework>net10.0</TargetFramework>", ImplicitProfileMarker)
                    : nullableOnly ? ("<TargetFramework>net10.0</TargetFramework>", NullableProfileMarker)
                    : defaultLanguage ? ("<ImplicitUsings>enable</ImplicitUsings>", DefaultProfileMarker)
                    : ("<LangVersion>14.0</LangVersion>", CompilerProfileMarker);
                var other = implicitOnly ? "<ImplicitUsings>enable</ImplicitUsings>" : "<Nullable>enable</Nullable>";
                const string placeholder = "<FixturePlaceholder />";
                Write(project, marker
                    .Replace(swapped, placeholder, StringComparison.Ordinal)
                    .Replace(other, swapped, StringComparison.Ordinal)
                    .Replace(placeholder, other, StringComparison.Ordinal));
                Assert.NotEqual(finding.MarkerDigest, HashFile(project));
                var rediscovered = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
                Assert.Equal(bin, rediscovered.FullPath);
                Assert.NotEqual(finding.MarkerDigest, rediscovered.MarkerDigest);
                break;
            case "replacement":
                var saved = Path.Combine(Root, "original.dll");
                var original = Tree(bin);
                File.Move(protectedOutput, saved);
                File.Copy(saved, protectedOutput);
                Assert.Equal(original, Tree(bin));
                break;
            case "restore-cache":
                Write(Path.Combine(obj, "project.nuget.cache"), "{}");
                var diagnostics = await scanner.ScanManualProjectFoldersAsync(plan);
                Assert.Equal(new DotnetBuildFolderObservation(Path.Combine(bin, "Debug", "net10.0"), home),
                    Assert.Single(diagnostics.ProjectFolders));
                Assert.Empty(diagnostics.BuiltObjImports);
                break;
            case "settings":
                Write(settings, """{"schemaVersion":1,"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}""");
                break;
            case "scope":
                plan = await Prepare(scanner, Root);
                break;
            case "missing-git":
                Assert.False(Directory.Exists(Path.Combine(home, ".git")));
                break;
        }

        var before = Tree(home);
        Assert.Null(await scanner.ObserveProjectFolderAsync(plan, finding, default));
        if (change is "ancestor" or "unknown" or "protected" or "restore-cache")
            Assert.Empty(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        Assert.Equal(before, Tree(home));
        Assert.False(File.Exists(Path.Combine(home, absent)));
    }

    private static string CreateAdmissionRepository(string home)
    {
        var git = Path.Combine(home, ".git");
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, name));
        Write(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Write(Path.Combine(git, "refs", "heads", "main"), StoreAdmissionCommit(git, StoreAdmissionObject(git, "tree", [])) + "\n");
        WriteAdmissionIndex(git);
        return git;
    }

    private static void WriteAdmissionIndex(string git, string? tracked = null)
    {
        byte[] index = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        if (tracked is not null)
        {
            var blob = Convert.FromHexString(StoreAdmissionObject(git, "blob", "Owned notes."u8));
            var name = Encoding.UTF8.GetBytes(tracked);
            var row = new byte[(62 + name.Length + 8) & ~7];
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(24), Convert.ToUInt32("100644", 8));
            BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(60), (ushort)name.Length);
            blob.CopyTo(row, 40);
            name.CopyTo(row, 62);
            index[11] = 1;
            index = [.. index, .. row];
        }
        File.WriteAllBytes(Path.Combine(git, "index"), [.. index, .. SHA1.HashData(index)]);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("Debug")]
    [InlineData("Release")]
    [InlineData("Both")]
    [InlineData("bin-new-child")]
    [InlineData("unknown-descendant")]
    [InlineData("replacement")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("unrelated-index-update")]
    [InlineData("unrelated-head-update")]
    [InlineData("settings")]
    public async Task ProjectFolderAdmissionTests_CompareFreshOwnedFolderState(string change)
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var target = obj;
        var relative = "obj";
        var binCase = change is "Debug" or "Release" or "Both" or "bin-new-child";
        var configurations = change == "Both" ? new[] { "Debug", "Release" }
            : new[] { change == "Release" ? "Release" : "Debug" };
        if (binCase)
        {
            foreach (var configuration in configurations)
                await BuildLibrary(project, configuration);
            target = Path.Combine(Root, "bin");
            relative = "bin";
        }
        var git = Path.Combine(Root, ".git");
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, name));
        Write(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        var head = Path.Combine(git, "refs", "heads", "main");
        var emptyTree = StoreAdmissionObject(git, "tree", []);
        Write(head, StoreAdmissionCommit(git, emptyTree) + "\n");
        var index = Path.Combine(git, "index");
        byte[] emptyIndex = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        File.WriteAllBytes(index, [.. emptyIndex, .. SHA1.HashData(emptyIndex)]);
        var settings = Path.Combine(Root, "settings.json");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings));
        var plan = await Prepare(scanner, Root);
        var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        var finding = Assert.Single(findings, folder => folder.FullPath == target);
        if (binCase)
        {
            foreach (var configuration in configurations)
            {
                var child = Assert.Single(findings, folder => folder.FullPath == Path.Combine(target, configuration));
                Assert.Null(await scanner.ObserveProjectFolderAsync(plan, child, default));
            }
        }
        var before = Tree(target);
        var legacy = await scanner.ScanManualAsync(plan);

        var reviewed = Assert.IsType<ProjectFolderSnapshot>(await scanner.ObserveProjectFolderAsync(plan, finding, default));
        Assert.Equal(target, reviewed.Tree.FullPath);
        Assert.Equal(relative, reviewed.Git.RepositoryRelativePath);
        Assert.Equal(before, Tree(target));
        var after = await scanner.ScanManualAsync(plan);
        Assert.Equal((legacy.Status, legacy.EntriesVisited, legacy.EstimatedBytes), (after.Status, after.EntriesVisited, after.EstimatedBytes));
        Assert.Equal(legacy.Omissions.OrderBy(pair => pair.Key), after.Omissions.OrderBy(pair => pair.Key));
        Assert.Equal(legacy.Items.Select(FileResult), after.Items.Select(FileResult));

        switch (change)
        {
            case "bin-new-child":
                Write(Path.Combine(target, "notes.txt"), "Owned notes.");
                break;
            case "unknown-descendant":
                Write(Path.Combine(obj, "notes.txt"), "Owned notes.");
                break;
            case "replacement":
                var previous = obj + "-previous";
                Directory.Move(obj, previous);
                Directory.CreateDirectory(obj);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(obj, Path.GetFileName(file)));
                Assert.Equal(before, Tree(obj));
                break;
            case "index":
            case "unrelated-index-update":
                var blob = Convert.FromHexString(StoreAdmissionObject(git, "blob", "Owned notes."u8));
                var name = Encoding.UTF8.GetBytes(change == "index" ? "obj/notes.txt" : "notes.txt");
                var row = new byte[(62 + name.Length + 8) & ~7];
                BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(24), Convert.ToUInt32("100644", 8));
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(60), (ushort)name.Length);
                blob.CopyTo(row, 40);
                name.CopyTo(row, 62);
                emptyIndex[11] = 1;
                byte[] populated = [.. emptyIndex, .. row];
                File.WriteAllBytes(index, [.. populated, .. SHA1.HashData(populated)]);
                break;
            case "head":
            case "unrelated-head-update":
                var notes = Convert.FromHexString(StoreAdmissionObject(git, "blob", "Owned notes."u8));
                var subtree = StoreAdmissionObject(git, "tree", [.. "100644 notes.txt\0"u8, .. notes]);
                var root = change == "head" ? StoreAdmissionObject(git, "tree", [.. "40000 obj\0"u8, .. Convert.FromHexString(subtree)]) : subtree;
                Write(head, StoreAdmissionCommit(git, root) + "\n");
                break;
            case "settings":
                Write(settings, """{"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}""");
                break;
        }

        var fresh = await scanner.ObserveProjectFolderAsync(plan, finding, default);
        Assert.Equal(change is "unchanged" or "Debug" or "Release" or "Both", reviewed.Matches(fresh));
        if (change is "unrelated-index-update" or "unrelated-head-update")
        {
            Assert.NotNull(fresh);
            Assert.True(reviewed.Tree.Matches(fresh.Tree));
            Assert.NotEqual(reviewed.Git.MetadataDigest, fresh.Git.MetadataDigest);
        }
        Assert.True(File.Exists(project));
        if (change is not ("unknown-descendant" or "bin-new-child"))
            Assert.Equal(before, Tree(target));
        Assert.Null(await scanner.ObserveProjectFolderAsync(plan, finding, new CancellationToken(true)));
        Assert.Null(await Scanner().ObserveProjectFolderAsync(plan, finding, default));
        if (change == "unchanged")
        {
            var other = Directory.CreateDirectory(Path.Combine(Root, "other")).FullName;
            Assert.Null(await scanner.ObserveProjectFolderAsync(await Prepare(scanner, other), finding, default));
        }
    }

    private static object FileResult(CleanItem item) => new { item.FullPath, item.Rule.Id, item.Kind, item.Identity,
        item.EstimatedBytes, item.LastWriteTimeUtc, item.InspectionReason, item.IsDirectory, item.Snapshot };

    private static string StoreAdmissionCommit(string git, string tree) => StoreAdmissionObject(git, "commit",
        Encoding.ASCII.GetBytes($"tree {tree}\nauthor Fixture <fixture@example.invalid> 1 +0000\ncommitter Fixture <fixture@example.invalid> 1 +0000\n\nOwned fixture\n"));

    private static string StoreAdmissionObject(string git, string kind, ReadOnlySpan<byte> payload)
    {
        byte[] raw = [.. Encoding.ASCII.GetBytes($"{kind} {payload.Length}\0"), .. payload];
        var id = Convert.ToHexStringLower(SHA1.HashData(raw));
        var bucket = Directory.CreateDirectory(Path.Combine(git, "objects", id[..2])).FullName;
        using var output = File.Create(Path.Combine(bucket, id[2..]));
        using var compressed = new ZLibStream(output, CompressionLevel.Optimal);
        compressed.Write(raw);
        return id;
    }
}

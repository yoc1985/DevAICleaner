using System.Security.Cryptography;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private const string FrameworkAttributeName = ".NETCoreApp,Version=v10.0.AssemblyAttributes.cs";
    private const int FrameworkAttributeLength = 200;
    private const string FrameworkAttributeSha256 = "93D67476196EBFC80D1D7D8844B91146CFD678D105F5CE635EB900CA40610C9B";
    private static readonly string[] FrameworkConfigurations = ["Debug", "Release"];

    [Fact]
    public async Task BuiltObjFrameworkEvidenceTests_ProducerEmitsTheSameRawLeafInBothConfigurationsAndOnReplay()
    {
        AssertPlainRebuildAncestry(Root);
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var project = Path.Combine(home, "Example.csproj");
        var witness = Path.Combine(home, ".mr73-prior-obj");
        var configurations = FrameworkConfigurations;
        var raw = configurations.ToDictionary(configuration => configuration,
            configuration => ReadFrameworkProducerLeaf(produced.Obj, produced.ObjEntries, configuration));
        Assert.Equal(raw["Debug"], raw["Release"]);

        var inputs = produced.Inputs.Keys.ToDictionary(path => path, RebuildInput);
        var witnessTree = RebuildTree(produced.Obj);
        Assert.Equal(produced.ObjEntries, witnessTree);
        Assert.False(Path.Exists(witness));

        // As in MR31, replay at the same path with bin retained but no prior obj at that path.
        // The dot-prefixed witness is outside the SDK's default items.
        Directory.Move(produced.Obj, witness);
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(home),
            path => string.Equals(Path.GetFileName(path), "obj", StringComparison.OrdinalIgnoreCase));
        AssertPreserved();

        await RestoreOffline(project);
        AssertRebuildTree("obj after offline restore", produced.RestoreEntries, RebuildTree(produced.Obj));
        AssertPackageFreeGraph(Path.Combine(produced.Obj, AssetsName), project, produced.Obj);
        AssertPreserved();

        foreach (var configuration in configurations)
        {
            var replay = await RunFixtureDotnet(["build", project, "--configuration", configuration, "--no-restore",
                "--disable-build-servers", .. NoDirectoryImports]);
            Assert.True(replay.ExitCode == 0, $"Offline build exit {replay.ExitCode}: {replay.Output}{replay.Errors}");
            var current = RebuildTree(produced.Obj);
            Assert.Equal(raw[configuration], ReadFrameworkProducerLeaf(produced.Obj, current, configuration));
            AssertProducerRestoreUnchanged(produced.RestoreEntries, current);
            AssertPreserved();
        }

        // Check both again after Release. All comparisons use raw bytes without normalization.
        var finalTree = RebuildTree(produced.Obj);
        foreach (var configuration in configurations)
            Assert.Equal(raw[configuration], ReadFrameworkProducerLeaf(produced.Obj, finalTree, configuration));

        void AssertPreserved()
        {
            AssertRebuildTree("bin", produced.BinEntries, RebuildTree(produced.Bin));
            AssertRebuildTree(".git", produced.GitEntries, RebuildTree(produced.Git));
            AssertRebuildTree("witness", witnessTree, RebuildTree(witness));
            Assert.All(inputs, input => Assert.Equal(input.Value, RebuildInput(input.Key)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "empty-source")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "fixture-packages")));
        }
    }

    private static byte[] ReadFrameworkProducerLeaf(string obj, (string Path, string? Digest)[] tree, string configuration)
    {
        var relative = Path.Combine(configuration, "net10.0", FrameworkAttributeName);
        var leaf = Assert.Single(tree, entry => entry.Path == relative);
        var bytes = File.ReadAllBytes(Path.Combine(obj, relative));
        Assert.Equal(FrameworkAttributeLength, bytes.Length);
        Assert.Equal(FrameworkAttributeSha256, Convert.ToHexString(SHA256.HashData(bytes)));
        Assert.Equal(FrameworkAttributeSha256, leaf.Digest);
        return bytes;
    }

    [Fact]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerOptInPreservesImportsAndReportsExactGenuineLeavesWithoutBin()
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var scanner = Scanner();
        var paths = FrameworkPaths(produced.Obj);
        var withBin = await Check();
        Assert.Equal(2, withBin.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count());
        var inspection = await scanner.InspectDotnetCleanupFoldersAsync(await Prepare(scanner, home));
        Assert.Contains(inspection, finding => finding.FullPath == produced.Bin && finding.Kind == DotnetCleanupFolderKind.Bin);
        Assert.DoesNotContain(inspection, finding => finding.FullPath == produced.Obj);

        var savedBin = Path.Combine(Root, "saved-bin");
        Directory.Move(produced.Bin, savedBin);
        Assert.False(Path.Exists(produced.Bin));
        var withoutBin = await Check();
        Assert.Empty(withoutBin.ProjectFolders);
        Assert.Empty(withoutBin.BuildOmissions);
        Assert.Equal(produced.ObjEntries, Tree(produced.Obj));
        Assert.Equal(produced.BinEntries, Tree(savedBin));
        Assert.Equal(produced.GitEntries, Tree(produced.Git));
        Assert.All(produced.Inputs, entry => Assert.Equal(entry.Value, HashFile(entry.Key)));

        FlipFrameworkByteWithoutChangingSizeOrWriteTime(paths[0]);
        var plan = await Prepare(scanner, home);
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        AssertFrameworkProofs(report, paths[1]);
        AssertFrameworkLegacyParity(await scanner.ScanManualProjectFoldersAsync(plan), report);
        AssertExactImports(report, produced.Obj, "Debug", "Release");

        async Task<ManualProjectScanResult> Check()
        {
            Assert.All(paths, path => Assert.Equal(FrameworkAttributeSha256, HashFile(path)));
            var plan = await Prepare(scanner, home);
            var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
            AssertExactImports(baseline, produced.Obj, "Debug", "Release");
            var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
            AssertFrameworkProofs(report, paths);
            AssertFrameworkLegacyParity(baseline, report);
            Assert.DoesNotContain(report.ProjectFolders, folder => folder.FullPath == produced.Obj);
            Assert.DoesNotContain(report.Scan.Items, item => paths.Contains(item.FullPath));
            return report;
        }
    }

    [Fact]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerDoesNotEnableProofForCatalogPreparedPlan()
    {
        var home = Path.Combine(Root, "project");
        var paths = SeedFrameworkProject(home);
        var preferences = Path.Combine(Root, "preferences", "settings.json");
        Write(preferences, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], preferences), new TestClock(Now));
        var ordinary = await Prepare(scanner, home);
        AssertFrameworkProofs(await scanner.ScanManualProjectFoldersAsync(ordinary, inspectBuiltObjFramework: true), paths);
        var store = new DetectionCatalogStore(Path.GetDirectoryName(preferences)!);
        var snapshot = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        var setup = await scanner.PrepareCatalogManualAsync(
            new(CleanMode.AiDev, ManualScopeKind.Folders, [home]), snapshot.Catalog);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(2, baseline.BuiltObjImports.Length);
        var requested = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        Assert.Empty(requested.BuiltObjFrameworkAttributes);
        AssertFrameworkLegacyParity(baseline, requested);
    }

    [Theory]
    [InlineData("BOM")]
    [InlineData("LF")]
    [InlineData("missing final CRLF")]
    [InlineData("wrong name")]
    [InlineData("wrong leaf case")]
    [InlineData("wrong configuration case")]
    [InlineData("wrong target directory")]
    [InlineData("linked leaf")]
    [InlineData("linked target directory")]
    [InlineData("named stream")]
    [InlineData("protected leaf")]
    [InlineData("tracked leaf")]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerRefusesOnlyTheIneligibleConfiguration(string mutation)
    {
        var home = Path.Combine(Root, "project");
        var paths = SeedFrameworkProject(home);
        var debug = paths[0];
        var target = Path.GetDirectoryName(debug)!;
        var bytes = File.ReadAllBytes(debug);
        switch (mutation)
        {
            case "BOM": File.WriteAllBytes(debug, [0xEF, 0xBB, 0xBF, .. bytes]); break;
            case "LF": File.WriteAllBytes(debug, bytes.Where(value => value != 0x0D).ToArray()); break;
            case "missing final CRLF": File.WriteAllBytes(debug, bytes[..^2]); break;
            case "wrong name": File.Move(debug, Path.Combine(target, "unexpected.AssemblyAttributes.cs")); break;
            case "wrong leaf case":
                var renamed = Path.Combine(target, "temporary.cs");
                File.Move(debug, renamed);
                File.Move(renamed, Path.Combine(target, FrameworkAttributeName.ToLowerInvariant()));
                break;
            case "wrong configuration case":
                var config = Path.GetDirectoryName(target)!;
                var obj = Path.GetDirectoryName(config)!;
                var moved = Path.Combine(obj, "temporary");
                Directory.Move(config, moved);
                Directory.Move(moved, Path.Combine(obj, "debug"));
                break;
            case "wrong target directory":
                Directory.Move(target, Path.Combine(Path.GetDirectoryName(target)!, "net10.1"));
                break;
            case "linked leaf":
                var otherFile = Path.Combine(Root, "elsewhere.cs");
                File.Move(debug, otherFile);
                File.CreateSymbolicLink(debug, otherFile);
                break;
            case "linked target directory":
                var otherDirectory = Path.Combine(Root, "elsewhere");
                Directory.Move(target, otherDirectory);
                Directory.CreateSymbolicLink(target, otherDirectory);
                break;
            case "named stream": File.WriteAllText(debug + ":extra", "synthetic"); break;
            case "protected leaf": break;
            case "tracked leaf":
                WriteAdmissionIndex(CreateAdmissionRepository(home), "obj/Debug/net10.0/" + FrameworkAttributeName);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        var scanner = mutation == "protected leaf" ? Scanner(debug) : Scanner();
        var plan = await Prepare(scanner, home);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Contains(ImportPaths(baseline), path => path.EndsWith(@"Release\net10.0\Own.GlobalUsings.g.cs", StringComparison.Ordinal));
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        AssertFrameworkProofs(report, paths[1]);
        AssertFrameworkLegacyParity(baseline, report);
    }

    [Theory]
    [InlineData("ancestor override")]
    [InlineData("unsupported profile")]
    [InlineData("ambiguous marker")]
    [InlineData("protected marker")]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerRequiresExactStagedProjectContext(string mutation)
    {
        var home = Path.Combine(Root, "left", "project");
        var sibling = Path.Combine(Root, "right", "project");
        var paths = SeedFrameworkProject(home);
        var otherPaths = SeedFrameworkProject(sibling);
        var marker = Path.Combine(home, "Own.csproj");
        switch (mutation)
        {
            case "ancestor override": Write(Path.Combine(Root, "left", "Directory.Build.props"), "<Project />"); break;
            case "unsupported profile":
                Write(marker, CompilerProfileMarker.Replace("enable</ImplicitUsings>", "disable</ImplicitUsings>", StringComparison.Ordinal));
                break;
            case "ambiguous marker": Write(Path.Combine(home, "Another.csproj"), CompilerProfileMarker); break;
            case "protected marker": break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var scanner = mutation == "protected marker" ? Scanner(marker) : Scanner();
        var plan = await Prepare(scanner, home, sibling);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        AssertFrameworkProofs(report, otherPaths);
        AssertFrameworkLegacyParity(baseline, report);
        Assert.All(paths, path => Assert.Equal(FrameworkAttributeSha256, HashFile(path)));
    }

    [Fact]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerReopensAnEarlierMatchAfterReadingAnotherProject()
    {
        var home = Path.Combine(Root, "left", "project");
        var sibling = Path.Combine(Root, "right", "project");
        var paths = SeedFrameworkProject(home);
        var otherPaths = SeedFrameworkProject(sibling);
        var boundary = 0;
        var changed = false;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (!IsFrameworkProjectCheckpoint(frames) || ++boundary != 2)
                return;
            FlipFrameworkByteWithoutChangingSizeOrWriteTime(paths[0]);
            changed = true;
        });
        var scanner = Scanner(clock);
        var plan = await Prepare(scanner, home, sibling);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        var unchanged = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        AssertFrameworkProofs(unchanged, [.. paths, .. otherPaths]);
        clock.Enabled = true;
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        Assert.True(changed, $"Saw only {boundary} framework project checkpoints.");
        clock.Enabled = false;
        AssertFrameworkProofs(report, [paths[1], .. otherPaths]);
        AssertFrameworkLegacyParity(baseline, report);
        AssertFrameworkProofs(await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true),
            [paths[1], .. otherPaths]);
    }

    [Theory]
    [InlineData("settings protection")]
    [InlineData("catalog protection")]
    [InlineData("equivalent settings revision")]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerRechecksLivePolicyBeforePublication(string change)
    {
        var home = Path.Combine(Root, "project");
        var paths = SeedFrameworkProject(home);
        var preferences = Path.Combine(Root, "preferences", "settings.json");
        const string initial = """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""";
        Write(preferences, initial);
        var store = new DetectionCatalogStore(Path.GetDirectoryName(preferences)!);
        var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        var replacement = change == "settings protection"
            ? JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { paths[0] } })
            : initial + "\r\n";
        var boundary = 0;
        var changed = false;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (!IsFrameworkProjectCheckpoint(frames) || ++boundary != 2)
                return;
            // Initial proof and policy bracket have both completed; the exact reopen is next.
            if (change == "catalog protection")
                Assert.Equal(CatalogStatus.Ready, store.Save(catalog, catalog.Catalog.WithAdditionalProtectedPaths([paths[0]])).Status);
            else
                Write(preferences, replacement);
            changed = true;
        });
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], preferences), clock);
        var plan = await Prepare(scanner, home);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        AssertFrameworkProofs(await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true), paths);
        clock.Enabled = true;
        var report = await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true);
        Assert.True(changed, $"Saw only {boundary} framework project checkpoints.");
        if (change == "catalog protection")
            Assert.Equal(paths[0], Assert.Single(Assert.IsType<CatalogSnapshot>(store.Open().Snapshot).Catalog.AdditionalProtectedPaths));
        else
            Assert.Equal(replacement, File.ReadAllText(preferences));
        Assert.All(paths, path => Assert.Equal(FrameworkAttributeSha256, HashFile(path)));
        Assert.Empty(report.BuiltObjFrameworkAttributes);
        AssertFrameworkLegacyParity(baseline, report);
    }

    [Fact]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerUsesOnlyEntryAndCandidateAllowanceLeftByLegacyReaders()
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var restoreHome = Path.Combine(Root, "restore-control");
        var npm = Path.Combine(Root, "npm-project");
        var (restoreMarker, restoreObj) = CreateProject(restoreHome);
        await RestoreOffline(restoreMarker);
        SeedMixedBudgetNpm(npm);
        var paths = FrameworkPaths(produced.Obj);
        var scanner = Scanner();
        var full = await Scan(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, false);
        Assert.True(HasLegacyResults(full));
        Assert.Equal(ScanStatus.Complete, full.Scan.Status);
        Assert.Equal(restoreObj, Assert.Single(full.ProjectFolders.OfType<DotnetRestoreFolderObservation>()).FullPath);
        var fullNpm = Assert.IsType<NpmScopeObservation>(full.Npm);
        Assert.Equal(new NpmFolderObservation(Path.Combine(npm, "node_modules"), npm), Assert.Single(fullNpm.Folders));
        AssertExactImports(full, produced.Obj, "Debug", "Release");
        AssertFrameworkProofs(await Scan(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, true), paths);

        var legacyCandidates = full.Scan.Items.Length + full.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count()
            + full.BuiltObjImports.Length + fullNpm.Folders.Length;
        Assert.Equal(10, legacyCandidates);
        foreach (var available in new[] { 0, 1, 2 })
        {
            var baseline = await Scan(ScanLimits.Default.MaxEntries, legacyCandidates + available, false);
            Assert.True(HasLegacyResults(baseline));
            var report = await Scan(ScanLimits.Default.MaxEntries, legacyCandidates + available, true);
            AssertFrameworkLegacyParity(baseline, report);
            AssertFrameworkProofs(report, available == 2 ? paths : []);
        }

        // Find the tightest cap that still publishes the existing proofs on this exact fixture.
        var high = full.Scan.EntriesVisited + 128;
        var low = full.Scan.EntriesVisited;
        Assert.True(HasLegacyResults(await Scan(high, ScanLimits.Default.MaxCandidates, false)));
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (HasLegacyResults(await Scan(mid, ScanLimits.Default.MaxCandidates, false)))
                high = mid;
            else
                low = mid + 1;
        }
        Assert.True(low > full.Scan.EntriesVisited);
        Assert.False(HasLegacyResults(await Scan(low - 1, ScanLimits.Default.MaxCandidates, false)));
        var tight = await Scan(low, ScanLimits.Default.MaxCandidates, false);
        Assert.True(HasLegacyResults(tight));
        var optedIn = await Scan(low, ScanLimits.Default.MaxCandidates, true);
        Assert.Empty(optedIn.BuiltObjFrameworkAttributes);
        AssertFrameworkLegacyParity(tight, optedIn);

        static bool HasLegacyResults(ManualProjectScanResult report) =>
            report is { Npm.Folders.Length: 1, BuiltObjImports.Length: 2 } &&
            report.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count() == 2 &&
            report.ProjectFolders.OfType<DotnetRestoreFolderObservation>().Count() == 1;

        async Task<ManualProjectScanResult> Scan(int entries, int candidates, bool optIn)
        {
            var limits = new ScanLimits(entries, candidates, ScanLimits.Default.MaxElapsed);
            var plan = await PrepareFrameworkScan(scanner, limits, home, restoreHome, npm);
            return await scanner.ScanManualProjectFoldersAsync(plan, inspectNpm: true, inspectBuiltObjFramework: optIn);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuiltObjFrameworkEvidenceTests_ScannerDeadlineOrCancellationCannotPublishAnIncompleteProof(bool cancel)
    {
        var home = Path.Combine(Root, "left", "project");
        var sibling = Path.Combine(Root, "right", "project");
        var paths = SeedFrameworkProject(home);
        var otherPaths = SeedFrameworkProject(sibling);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(5);
        var boundary = 0;
        var clock = new ImportBoundaryClock(frames =>
        {
            if (IsFrameworkProjectCheckpoint(frames) && ++boundary == 2 && entered.TrySetResult())
                Assert.True(release.Wait(watchdog));
        });
        var scanner = Scanner(clock);
        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, TimeSpan.FromSeconds(2));
        var plan = await PrepareFrameworkScan(scanner, limits, home, sibling);
        var baseline = await scanner.ScanManualProjectFoldersAsync(plan);
        Assert.Equal(ScanStatus.Complete, baseline.Scan.Status);
        Assert.Equal(4, baseline.BuiltObjImports.Length);
        AssertFrameworkProofs(await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true), [.. paths, .. otherPaths]);

        clock.Enabled = true;
        var pending = scanner.ScanManualProjectFoldersAsync(plan, cancellation.Token, inspectBuiltObjFramework: true);
        try
        {
            var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
            Assert.True(first == entered.Task, first == pending ? $"Scan finished first: {(await pending).Scan.Status}" : null);
            if (cancel)
                cancellation.Cancel();
            var report = await pending.WaitAsync(watchdog);
            Assert.Empty(report.BuiltObjFrameworkAttributes);
            if (cancel)
            {
                Assert.Equal(ScanStatus.Cancelled, report.Scan.Status);
                Assert.Empty(report.Scan.Items);
                Assert.Empty(report.ProjectFolders);
                Assert.Empty(report.BuildOmissions);
                Assert.Empty(report.BuiltObjImports);
            }
            else
                AssertFrameworkLegacyParity(baseline, report);
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            Assert.Contains(SkipReason.ScanBusy, (await scanner.ScanManualAsync(plan)).Omissions.Keys);
            release.Set();
            await draining.WaitAsync(watchdog);
            clock.Enabled = false;
            AssertFrameworkProofs(await scanner.ScanManualProjectFoldersAsync(plan, inspectBuiltObjFramework: true), [.. paths, .. otherPaths]);
            Assert.Empty(report.BuiltObjFrameworkAttributes);
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(watchdog);
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(watchdog);
        }
    }

    private static bool IsFrameworkProjectCheckpoint(string[] frames) =>
        frames.Contains("CompleteBuiltObjFrameworkInspection") && frames.Contains("InspectBuiltObjImports") &&
        !frames.Contains("ReadBuiltObjImports");

    private static async Task<ManualScanPlan> PrepareFrameworkScan(WindowsScanner scanner, ScanLimits limits, params string[] roots)
    {
        var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, roots, limits: limits));
        Assert.Equal(ScanStatus.Complete, prepared.Status);
        return Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan);
    }

    private static string[] FrameworkPaths(string obj) =>
        [.. FrameworkConfigurations.Select(configuration => Path.Combine(obj, configuration, "net10.0", FrameworkAttributeName))];

    private static string[] SeedFrameworkProject(string home)
    {
        var debugImport = SeedImport(home);
        var paths = FrameworkPaths(Path.Combine(home, "obj"));
        var releaseImport = Path.Combine(Path.GetDirectoryName(paths[1])!, Path.GetFileName(debugImport));
        Directory.CreateDirectory(Path.GetDirectoryName(releaseImport)!);
        File.Copy(debugImport, releaseImport);
        // Probe capture, not a reconstruction from the SDK target text.
        var bytes = Convert.FromHexString(
            "2F2F203C6175746F67656E657261746564202F3E0D0A7573696E672053797374656D3B0D0A" +
            "7573696E672053797374656D2E5265666C656374696F6E3B0D0A5B617373656D626C793A20" +
            "676C6F62616C3A3A53797374656D2E52756E74696D652E56657273696F6E696E672E546172" +
            "6765744672616D65776F726B41747472696275746528222E4E4554436F72654170702C5665" +
            "7273696F6E3D7631302E30222C204672616D65776F726B446973706C61794E616D65203D20" +
            "222E4E45542031302E3022295D0D0A");
        Assert.Equal(FrameworkAttributeLength, bytes.Length);
        Assert.Equal(FrameworkAttributeSha256, Convert.ToHexString(SHA256.HashData(bytes)));
        foreach (var path in paths)
            File.WriteAllBytes(path, bytes);
        return paths;
    }

    private static void FlipFrameworkByteWithoutChangingSizeOrWriteTime(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal(FrameworkAttributeSha256, Convert.ToHexString(SHA256.HashData(bytes)));
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(bytes.LongLength, new FileInfo(path).Length);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.NotEqual(FrameworkAttributeSha256, HashFile(path));
    }

    private static void AssertFrameworkProofs(ManualProjectScanResult report, params string[] expected)
    {
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            report.BuiltObjFrameworkAttributes.Select(proof => proof.FullPath).Order(StringComparer.Ordinal));
        Assert.All(report.BuiltObjFrameworkAttributes, proof => Assert.Equal(FrameworkAttributeSha256, proof.Sha256));
    }

    private static void AssertFrameworkLegacyParity(ManualProjectScanResult baseline, ManualProjectScanResult optIn)
    {
        Assert.Empty(baseline.BuiltObjFrameworkAttributes);
        AssertSameFlatScan(baseline.Scan, optIn.Scan);
        Assert.Equal(baseline.ProjectFolders.ToArray(), optIn.ProjectFolders.ToArray());
        Assert.Equal(baseline.BuildOmissions.OrderBy(entry => entry.Key), optIn.BuildOmissions.OrderBy(entry => entry.Key));
        Assert.Equal(baseline.BuiltObjImports.ToArray(), optIn.BuiltObjImports.ToArray());
        if (baseline.Npm is not { } npm)
            Assert.Null(optIn.Npm);
        else
        {
            var actual = Assert.IsType<NpmScopeObservation>(optIn.Npm);
            Assert.Equal(npm.Folders.ToArray(), actual.Folders.ToArray());
            Assert.Equal(npm.Omissions.OrderBy(entry => entry.Key), actual.Omissions.OrderBy(entry => entry.Key));
        }
    }
}

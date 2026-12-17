using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private const string GlobalUsingsSha256 = "A3C6048BB4D922B1799A9977F84362A3787B68810CAC67AA86AC3AA23295F227";
    private const string GlobalUsingsName = "Example.GlobalUsings.g.cs";

    [Fact]
    public async Task BuiltObjImportEvidenceTests_ExactLeavesAreIndependentOfBinAndDoNotAdmitBuiltObj()
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var scanner = Scanner();
        var plan = await Prepare(scanner, home);
        var report = await scanner.ScanManualProjectFoldersAsync(plan);
        AssertExactImports(report, produced.Obj, "Debug", "Release");
        Assert.Equal(2, report.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count());
        var cleanup = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        Assert.Contains(cleanup, finding => finding.FullPath == produced.Bin && finding.Kind == DotnetCleanupFolderKind.Bin);
        Assert.DoesNotContain(cleanup, finding => finding.FullPath == produced.Obj);

        Directory.Move(produced.Bin, Path.Combine(Root, "saved-bin"));
        Assert.False(Path.Exists(produced.Bin));
        report = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, home));
        AssertExactImports(report, produced.Obj, "Debug", "Release");
        Assert.Empty(report.ProjectFolders);
        Assert.Empty(report.BuildOmissions);
        Assert.Equal(produced.ObjEntries, Tree(produced.Obj));
        Assert.Equal(produced.GitEntries, Tree(produced.Git));
        Assert.All(produced.Inputs, entry => Assert.Equal(entry.Value, HashFile(entry.Key)));
    }

    [Theory]
    [InlineData("same length and write time")]
    [InlineData("BOM")]
    [InlineData("directive order")]
    [InlineData("missing final CRLF")]
    [InlineData("wrong stem")]
    [InlineData("wrong case")]
    [InlineData("wrong target directory")]
    [InlineData("linked leaf")]
    [InlineData("named stream")]
    [InlineData("protected leaf")]
    [InlineData("tracked leaf")]
    public async Task BuiltObjImportEvidenceTests_RefusesOnlyTheIneligibleLeaf(string mutation)
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var debug = GlobalUsingsPath(produced.Obj, "Debug");
        Assert.Equal(GlobalUsingsSha256, HashFile(debug));
        var bytes = File.ReadAllBytes(debug);
        switch (mutation)
        {
            case "same length and write time":
                var stamp = File.GetLastWriteTimeUtc(debug);
                var text = Encoding.UTF8.GetString(bytes);
                File.WriteAllBytes(debug, Encoding.UTF8.GetBytes(text.Replace("System.IO;", "System.IX;", StringComparison.Ordinal)));
                File.SetLastWriteTimeUtc(debug, stamp);
                Assert.Equal(bytes.LongLength, new FileInfo(debug).Length);
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(debug));
                Assert.NotEqual(GlobalUsingsSha256, HashFile(debug));
                break;
            case "BOM":
                File.WriteAllBytes(debug, [0xEF, 0xBB, 0xBF, .. bytes]);
                break;
            case "directive order":
                var lines = Encoding.UTF8.GetString(bytes).Split("\r\n");
                (lines[1], lines[2]) = (lines[2], lines[1]);
                File.WriteAllBytes(debug, Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
                break;
            case "missing final CRLF":
                Assert.True(bytes.AsSpan().EndsWith("\r\n"u8));
                File.WriteAllBytes(debug, bytes[..^2]);
                break;
            case "wrong stem":
                File.Move(debug, Path.Combine(Path.GetDirectoryName(debug)!, "Other.GlobalUsings.g.cs"));
                break;
            case "wrong case":
                File.Move(debug, Path.Combine(Path.GetDirectoryName(debug)!, "temporary-name.cs"));
                File.Move(Path.Combine(Path.GetDirectoryName(debug)!, "temporary-name.cs"),
                    Path.Combine(Path.GetDirectoryName(debug)!, "example.GlobalUsings.g.cs"));
                break;
            case "wrong target directory":
                var target = Path.GetDirectoryName(debug)!;
                Directory.Move(target, Path.Combine(Path.GetDirectoryName(target)!, "net10.1"));
                break;
            case "linked leaf":
                var linked = Path.Combine(Root, "synthetic.cs");
                File.Move(debug, linked);
                File.CreateSymbolicLink(debug, linked);
                break;
            case "named stream":
                File.WriteAllText(debug + ":extra", "synthetic");
                break;
            case "protected leaf":
                break;
            case "tracked leaf":
                WriteAdmissionIndex(produced.Git, "obj/Debug/net10.0/" + GlobalUsingsName);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var scanner = mutation == "protected leaf" ? Scanner(debug) : Scanner();
        var report = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, home));
        AssertExactImports(report, produced.Obj, "Release");
        Assert.DoesNotContain(report.ProjectFolders, folder => folder.FullPath == produced.Obj);
    }

    [Theory]
    [InlineData("ancestor override")]
    [InlineData("unsupported profile")]
    [InlineData("ambiguous marker")]
    public async Task BuiltObjImportEvidenceTests_RequiresTheBoundProjectContext(string mutation)
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        switch (mutation)
        {
            case "ancestor override":
                Write(Path.Combine(Root, "Directory.Build.props"), "<Project />");
                break;
            case "unsupported profile":
                Write(Path.Combine(home, "Example.csproj"),
                    CompilerProfileMarker.Replace("enable</ImplicitUsings>", "disable</ImplicitUsings>", StringComparison.Ordinal));
                break;
            case "ambiguous marker":
                Write(Path.Combine(home, "Another.csproj"), CompilerProfileMarker);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var scanner = Scanner();
        var report = await scanner.ScanManualProjectFoldersAsync(await Prepare(scanner, home));
        AssertExactImports(report, produced.Obj);
        Assert.Equal(produced.ObjEntries, Tree(produced.Obj));
    }

    [Fact]
    public async Task BuiltObjImportEvidenceTests_SupplementalCapsPreserveLegacyResultsAndDiagnostics()
    {
        var produced = await BuildProducerSnapshot();
        var home = Path.GetDirectoryName(produced.Obj)!;
        var restoreHome = Path.Combine(Root, "restore-control");
        var (restoreMarker, restoreObj) = CreateProject(restoreHome);
        await RestoreOffline(restoreMarker);
        var scanner = Scanner();
        var plan = await Prepare(scanner, home, restoreHome);
        var full = await scanner.ScanManualProjectFoldersAsync(plan);
        AssertExactImports(full, produced.Obj, "Debug", "Release");
        Assert.Equal(2, full.ProjectFolders.OfType<DotnetBuildFolderObservation>().Count());
        Assert.Equal(restoreObj, Assert.Single(full.ProjectFolders.OfType<DotnetRestoreFolderObservation>()).FullPath);
        Assert.Equal(5, full.Scan.Items.Length);

        // Two bin configurations take 16 supplemental entries including rechecks.
        // Leave one spare, not enough to prove the new leaves.
        ScanLimits[] caps =
        [
            new(full.Scan.EntriesVisited + 17, ScanLimits.Default.MaxCandidates, ScanLimits.Default.MaxElapsed),
            new(ScanLimits.Default.MaxEntries, full.Scan.Items.Length + 2, ScanLimits.Default.MaxElapsed)
        ];
        foreach (var cap in caps)
        {
            var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
                [home, restoreHome], limits: cap));
            var limited = await scanner.ScanManualProjectFoldersAsync(Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan));
            Assert.Empty(limited.BuiltObjImports);
            Assert.Equal(full.ProjectFolders.ToArray(), limited.ProjectFolders.ToArray());
            Assert.Equal(full.BuildOmissions.OrderBy(entry => entry.Key), limited.BuildOmissions.OrderBy(entry => entry.Key));
            AssertSameFlatScan(full.Scan, limited.Scan);
        }

        var stopped = await scanner.ScanManualProjectFoldersAsync(plan, new CancellationToken(canceled: true));
        Assert.Equal(ScanStatus.Cancelled, stopped.Scan.Status);
        Assert.Empty(stopped.BuiltObjImports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuiltObjImportEvidenceTests_SupplementalWallTimeoutOrCancellationDoesNotPublishPartialProof(bool cancel)
    {
        var produced = await BuildProducerSnapshot();
        Directory.Move(produced.Bin, Path.Combine(Root, "saved-bin"));
        var home = Path.GetDirectoryName(produced.Obj)!;
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(5);
        var clock = new BuildBoundaryClock(() => { entered.SetResult(); Assert.True(release.Wait(watchdog)); });
        var scanner = Scanner(clock);
        var limits = new ScanLimits(ScanLimits.Default.MaxEntries, ScanLimits.Default.MaxCandidates, TimeSpan.FromSeconds(2));
        var prepared = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [home], limits: limits));
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(prepared.Plan);
        var baseline = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Complete, baseline.Status);
        Assert.True(baseline.EntriesVisited > 0);
        var pending = scanner.ScanManualProjectFoldersAsync(plan, cancellation.Token, new InlineProgress(progress =>
        {
            if (progress.Totals.EntriesVisited == baseline.EntriesVisited)
                clock.Arm();
        }));
        try
        {
            var first = await Task.WhenAny(entered.Task, pending).WaitAsync(watchdog);
            Assert.True(first == entered.Task, first == pending ? $"Scan finished first: {(await pending).Scan.Status}" : null);
            if (cancel)
                cancellation.Cancel();
            var report = await pending.WaitAsync(watchdog);
            Assert.Empty(report.BuiltObjImports);
            Assert.Empty(report.ProjectFolders);
            Assert.Empty(report.BuildOmissions);
            if (cancel)
            {
                Assert.Equal(ScanStatus.Cancelled, report.Scan.Status);
                Assert.Empty(report.Scan.Items);
            }
            else
                AssertSameFlatScan(baseline, report.Scan);
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            release.Set();
            await draining.WaitAsync(watchdog);
            AssertExactImports(await scanner.ScanManualProjectFoldersAsync(plan), produced.Obj, "Debug", "Release");
        }
        finally
        {
            release.Set();
            await pending.WaitAsync(watchdog);
        }
    }

    private static void AssertSameFlatScan(ScanResult expected, ScanResult actual)
    {
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Progress, actual.Progress);
        Assert.Equal(expected.EstimatedBytes, actual.EstimatedBytes);
        Assert.Equal(expected.Omissions.OrderBy(entry => entry.Key), actual.Omissions.OrderBy(entry => entry.Key));
        // CleanItem is a reference type: compare each row's observable fields, not its allocation.
        Assert.Equal(expected.Items.Select(Row), actual.Items.Select(Row));

        static object Row(CleanItem item) => new
        {
            item.FullPath, item.Rule, item.Kind, item.Identity, item.EstimatedBytes, item.LastWriteTimeUtc,
            item.InspectionReason, item.IsDirectory, item.RecyclingAvailable
        };
    }

    private static string GlobalUsingsPath(string obj, string configuration) =>
        Path.Combine(obj, configuration, "net10.0", GlobalUsingsName);

    private static void AssertExactImports(ManualProjectScanResult report, string obj, params string[] configurations)
    {
        var paths = configurations.Select(configuration => GlobalUsingsPath(obj, configuration)).ToArray();
        Assert.All(paths, path => Assert.Equal(GlobalUsingsSha256, HashFile(path)));
        Assert.Equal(paths, report.BuiltObjImports.Select(proof => proof.FullPath).Order(StringComparer.Ordinal));
        Assert.All(report.BuiltObjImports, proof => Assert.Equal(GlobalUsingsSha256, proof.Sha256));
    }
}

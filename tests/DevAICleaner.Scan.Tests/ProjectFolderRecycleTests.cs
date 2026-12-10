using System.Runtime.InteropServices;
using DevAICleaner.Core;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32.SafeHandles;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("obj")]
    [InlineData("bin")]
    public async Task ProjectFolderRecycleTests_OnlyConfirmedExactFolderCanReceiveAReceipt(string kind)
    {
        var fixture = await PreparePermanentFolder(kind);
        using var lifetime = new CancellationTokenSource();
        var marked = fixture.Reviewed.Tree;
        var before = Tree(Root);
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [marked], lifetime.Token));
        Assert.Equal(fixture.Target, review.FullPath);
        Assert.Contains("Papelera", review.ActionText, StringComparison.Ordinal);
        Assert.Contains("después de la última comprobación", review.WholeFolderText, StringComparison.Ordinal);

        var confirmed = false;
        var calls = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, presented =>
        {
            Assert.Same(review, presented);
            confirmed = true;
            return true;
        }, (target, approve, _) =>
        {
            calls++;
            Assert.True(confirmed);
            Assert.Equal(fixture.Target, target.Path);
            Assert.Equal(marked.ProjectIdentity.VolumeId, target.Volume);
            Assert.Equal(marked.Entries.Where(entry => !entry.Directory).Sum(entry => entry.Stamp.Size), target.PayloadBytes);
            Assert.True(approve());
            Assert.False(approve());
            lifetime.Cancel(); // Revocation after approval must not erase a settled receipt.
            return Reply(RecycleStatus.Recycled);
        });

        Assert.Equal(1, calls);
        Assert.Equal(ProjectFolderRecycleStatus.Recycled, result.Status);
        Assert.Equal("Synthetic transport result.", result.ShellDetail);
        Assert.Null(result.PreflightDetail);
        Assert.Equal(before, Tree(Root));
    }

    [Theory]
    [InlineData("obj", AssetsName)]
    [InlineData("bin", @"Release\net10.0\Example.dll")]
    [InlineData("obj", "")]
    public async Task ProjectFolderRecycleTests_NativeDeleteSharingRefusesWithoutSubmitting(string kind, string relative)
    {
        using var lifetime = new CancellationTokenSource();
        SafeFileHandle? readLock = null;
        try
        {
            var fixture = await PreparePermanentFolder(kind, beforeDiscovery: target =>
            {
                readLock = relative.Length == 0
                    ? OpenDirectoryReadLock(target)
                    : File.OpenHandle(Path.Combine(target, relative), FileMode.Open, FileAccess.Read, FileShare.Read);
                Assert.False(readLock.IsInvalid);
            });
            var before = Tree(Root);
            var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
                fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
            var presentations = 0;
            var submissions = 0;
            var result = await fixture.Scanner.RecycleProjectFolderAsync(review,
                _ => { presentations++; return true; }, (_, _, _) => { submissions++; return Reply(RecycleStatus.Uncertain); });

            Assert.Equal(1, presentations);
            Assert.Equal(0, submissions);
            Assert.Equal(ProjectFolderRecycleStatus.RefusedOriginalVerified, result.Status);
            Assert.Null(result.ShellDetail);
            Assert.Contains("uso compartido antes de enviar", result.PreflightDetail, StringComparison.Ordinal);
            Assert.True(fixture.Reviewed.Matches(await fixture.Scanner.ObserveProjectFolderAsync(
                fixture.Plan, fixture.Reviewed.Tree, lifetime.Token)));
            Assert.Equal(before, Tree(Root));
        }
        finally { readLock?.Dispose(); }
    }

    [Theory]
    [InlineData("obj", FileShare.Read | FileShare.Delete)]
    [InlineData("bin", FileShare.Read)] // The locked obj prerequisite is outside the reviewed bin.
    public async Task ProjectFolderRecycleTests_CompatibleOrUnselectedReaderDoesNotPreventHandoff(string kind, FileShare share)
    {
        using var lifetime = new CancellationTokenSource();
        var fixture = await PreparePermanentFolder(kind);
        using var readLock = File.OpenHandle(Path.Combine(fixture.Reviewed.Tree.ProjectPath, "obj", AssetsName),
            FileMode.Open, FileAccess.Read, share);
        var before = Tree(Root);
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
        var submissions = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ => true, (_, approve, _) =>
        {
            submissions++;
            Assert.True(approve());
            return Reply(RecycleStatus.Recycled);
        });

        Assert.Equal(1, submissions);
        Assert.Equal(ProjectFolderRecycleStatus.Recycled, result.Status);
        Assert.Equal(before, Tree(Root));
    }

    [Fact]
    public async Task ProjectFolderRecycleTests_PreflightAndManifestShareTheEntryBudget()
    {
        var fixture = await PreparePermanentFolder("obj");
        var report = await fixture.Scanner.ScanManualProjectFoldersAsync(fixture.Plan);
        using var lifetime = new CancellationTokenSource();
        ProjectFolderRecycleReview? review = null;
        // Find the tightest ceiling that permits the unmodified read-only review.
        for (var entries = report.Scan.EntriesVisited; entries < report.Scan.EntriesVisited + 32; entries++)
        {
            var limits = new ScanLimits(entries, ScanLimits.Default.MaxCandidates, ScanLimits.Default.MaxElapsed);
            var preparation = await fixture.Scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
                [fixture.Reviewed.Tree.ProjectPath], limits: limits));
            review = await fixture.Scanner.PrepareProjectFolderRecycleAsync(
                Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan), [fixture.Reviewed.Tree], lifetime.Token);
            if (review is not null)
                break;
        }
        Assert.NotNull(review);
        var before = Tree(Root);
        var submissions = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ => true,
            (_, _, _) => { submissions++; return Reply(RecycleStatus.Uncertain); });

        Assert.Equal(0, submissions);
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, result.Status);
        Assert.Null(result.PreflightDetail);
        Assert.Equal(before, Tree(Root));
    }

    [Theory]
    [InlineData("membership")]
    [InlineData("git")]
    [InlineData("policy")]
    [InlineData("unreadable")]
    [InlineData("later-payload", true)]
    public async Task ProjectFolderRecycleTests_LockDoesNotEstablishIntactnessWithStaleOrUnreadableEvidence(
        string change, bool sharingProbeRefused = false)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
        if (change == "later-payload")
            File.AppendAllText(Path.Combine(fixture.Target, "project.nuget.cache"), "\n");
        else if (change != "unreadable")
            ChangeRecycleFixture(fixture, change);
        var before = Tree(Root);
        var submissions = 0;
        ProjectFolderRecycleResult result;
        using (File.OpenHandle(Path.Combine(fixture.Target, AssetsName), FileMode.Open, FileAccess.Read,
            FileShare.Read))
        using (change == "unreadable" ? File.OpenHandle(Path.Combine(fixture.Target, "project.nuget.cache"),
            FileMode.Open, FileAccess.Read, FileShare.None) : null)
            result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ => true,
                (_, _, _) => { submissions++; return Reply(RecycleStatus.Uncertain); });

        Assert.Equal(0, submissions);
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, result.Status);
        Assert.Null(result.ShellDetail);
        if (sharingProbeRefused)
            Assert.Contains("uso compartido antes de enviar", result.PreflightDetail, StringComparison.Ordinal);
        else
            Assert.Null(result.PreflightDetail);
        Assert.Equal(before, Tree(Root));
    }

    private static SafeFileHandle OpenDirectoryReadLock(string path)
    {
        const uint GenericRead = 0x8000_0000, OpenExisting = 3, BackupSemantics = 0x0200_0000;
        return CreateFile(path, GenericRead, FileShare.Read, 0, OpenExisting, BackupSemantics, 0);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access,
        FileShare share, nint security, uint disposition, uint flags, nint template);

    [Theory]
    [InlineData("unselected")]
    [InlineData("mixed")]
    [InlineData("nested")]
    [InlineData("two-projects")]
    [InlineData("wrong-scanner")]
    [InlineData("no-lifetime")]
    public async Task ProjectFolderRecycleTests_RequiresOneMarkedQualifiedProjectRoot(string condition)
    {
        var fixture = await PreparePermanentFolder("bin");
        using var lifetime = new CancellationTokenSource();
        var scanner = condition == "wrong-scanner" ? Scanner() : fixture.Scanner;
        var findings = await fixture.Scanner.InspectDotnetCleanupFoldersAsync(fixture.Plan);
        var bin = Assert.Single(findings, finding => finding.Kind == DotnetCleanupFolderKind.Bin);
        var nested = Assert.Single(findings, finding => finding.Kind == DotnetCleanupFolderKind.Debug);
        var plan = condition == "two-projects" ? await Prepare(scanner, bin.ProjectPath,
            Path.Combine(Root, "another-project")) : fixture.Plan;
        var before = Tree(Root);

        var review = await scanner.PrepareProjectFolderRecycleAsync(plan, condition switch
        {
            "unselected" => [],
            "mixed" => [bin, nested],
            "nested" => [nested],
            _ => [bin]
        }, condition == "no-lifetime" ? default : lifetime.Token);

        Assert.Null(review);
        Assert.Equal(before, Tree(Root));
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("presentation-error")]
    [InlineData("revoked")]
    [InlineData("superseded")]
    [InlineData("permanent-only")]
    public async Task ProjectFolderRecycleTests_NoRecycleAuthorityMeansNoHandoff(string condition)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var before = Tree(Root);
        var real = await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token);
        Assert.NotNull(real);
        var offer = condition switch
        {
            "permanent-only" => new ProjectFolderRecycleReview(fixture.Reviewed.Tree.FullPath),
            "superseded" => await Supersede(),
            _ => real
        };
        var presentations = 0;
        var calls = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(offer, _ =>
        {
            presentations++;
            if (condition == "presentation-error")
                throw new InvalidOperationException("Synthetic presentation failure.");
            if (condition == "revoked")
                lifetime.Cancel();
            return condition != "declined";
        }, (_, _, _) => { calls++; return Reply(RecycleStatus.Uncertain); });

        Assert.Equal(condition is "superseded" or "permanent-only" ? 0 : 1, presentations);
        Assert.Equal(0, calls);
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, result.Status);
        Assert.Equal(before, Tree(Root));

        var replay = await fixture.Scanner.RecycleProjectFolderAsync(offer, _ => true,
            (_, _, _) => { calls++; return Reply(RecycleStatus.Uncertain); });
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, replay.Status);
        Assert.Equal(0, calls);

        async Task<ProjectFolderRecycleReview> Supersede()
        {
            Assert.NotNull(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
                fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
            return real;
        }
    }

    [Theory]
    [InlineData("membership")]
    [InlineData("payload")]
    [InlineData("git")]
    [InlineData("policy")]
    [InlineData("protection")]
    public async Task ProjectFolderRecycleTests_ChangeBeforeTransportPreventsHandoff(string change)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
        (string Path, string? Digest)[]? beforeHandoff = null;
        var calls = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ =>
        {
            ChangeRecycleFixture(fixture, change);
            beforeHandoff = Tree(Root);
            return true;
        }, (_, _, _) => { calls++; return Reply(RecycleStatus.Uncertain); });

        Assert.NotNull(beforeHandoff);
        Assert.Equal(0, calls);
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, result.Status);
        Assert.Equal(beforeHandoff, Tree(Root));
    }

    [Theory]
    [InlineData("membership")]
    [InlineData("payload")]
    [InlineData("identity")]
    [InlineData("git")]
    [InlineData("policy")]
    [InlineData("protection")]
    [InlineData("revoked")]
    public async Task ProjectFolderRecycleTests_FinalNativeApprovalRejectsChangedOrRevokedReview(string change)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
        (string Path, string? Digest)[]? beforeApproval = null;
        bool? admitted = null;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ => true, (target, approve, _) =>
        {
            Assert.Equal(fixture.Target, target.Path);
            if (change == "revoked")
                lifetime.Cancel();
            else
                ChangeRecycleFixture(fixture, change);
            beforeApproval = Tree(Root);
            admitted = approve();
            return Reply(RecycleStatus.AdmissionRefused);
        });

        Assert.Equal(false, admitted);
        Assert.NotNull(beforeApproval);
        Assert.Equal(beforeApproval, Tree(Root));
        Assert.Equal(change == "revoked" ? ProjectFolderRecycleStatus.RefusedOriginalVerified
            : ProjectFolderRecycleStatus.Indeterminate, result.Status);
    }

    [Theory]
    [InlineData("native-refused")]
    [InlineData("native-cancelled")]
    [InlineData("naked-receipt")]
    [InlineData("no-receipt")]
    [InlineData("contradictory-veto")]
    public async Task ProjectFolderRecycleTests_ReportsOnlyEvidenceActuallyEstablished(string condition)
    {
        var fixture = await PreparePermanentFolder("obj");
        using var lifetime = new CancellationTokenSource();
        var before = Tree(Root);
        var review = Assert.IsType<ProjectFolderRecycleReview>(await fixture.Scanner.PrepareProjectFolderRecycleAsync(
            fixture.Plan, [fixture.Reviewed.Tree], lifetime.Token));
        var calls = 0;
        var result = await fixture.Scanner.RecycleProjectFolderAsync(review, _ => true, (_, approve, _) =>
        {
            calls++;
            if (condition is "no-receipt" or "contradictory-veto" or "native-cancelled")
                Assert.True(approve());
            return Reply(condition switch
            {
                "native-refused" => RecycleStatus.Refused,
                "native-cancelled" => RecycleStatus.Cancelled,
                "naked-receipt" => RecycleStatus.Recycled,
                "contradictory-veto" => RecycleStatus.AdmissionRefused,
                _ => RecycleStatus.Uncertain
            });
        });

        Assert.Equal(1, calls);
        Assert.Equal(condition is "native-refused" or "native-cancelled" ? ProjectFolderRecycleStatus.RefusedOriginalVerified
            : ProjectFolderRecycleStatus.Indeterminate, result.Status);
        Assert.Null(result.PreflightDetail);
        Assert.Equal(before, Tree(Root));
    }

    [Fact]
    public async Task ProjectFolderRecycleTests_ExpiredReviewCannotBePresentedOrSent()
    {
        var fixture = await PreparePermanentFolder("obj");
        var clock = new RecycleReviewClock();
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(new(Temp, [], fixture.Settings), clock);
        var plan = await Prepare(scanner, fixture.Reviewed.Tree.ProjectPath);
        using var lifetime = new CancellationTokenSource();
        var review = Assert.IsType<ProjectFolderRecycleReview>(await scanner.PrepareProjectFolderRecycleAsync(
            plan, [fixture.Reviewed.Tree], lifetime.Token));
        var before = Tree(Root);
        clock.Seconds = 120;
        var presented = false;
        var sent = false;
        var result = await scanner.RecycleProjectFolderAsync(review, _ => { presented = true; return true; },
            (_, _, _) => { sent = true; return Reply(RecycleStatus.Uncertain); });
        Assert.False(presented);
        Assert.False(sent);
        Assert.Equal(ProjectFolderRecycleStatus.NotHandedOff, result.Status);
        Assert.Equal(before, Tree(Root));
    }

    [Fact]
    public async Task ProjectFolderRecycleTests_NativeLeadInNeverExchangesTheFileAndFolderGuards()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Root, "bin")).FullName;
        Write(Path.Combine(directory, "keep.txt"), "A synthetic folder fixture.");
        var file = Path.Combine(Root, "obj");
        Write(file, "A synthetic file named obj, not an obj folder.");
        var before = Tree(Root);
        var service = new SafeRecycleBinService();
        var called = false;
        var fileResult = await service.MoveToRecycleBinAsync(directory, Deny, default);
        var folderResult = await service.MoveProjectFolderToRecycleBinAsync(new(file, Guid.Empty, 1), Deny, default);
        Assert.False(called);
        Assert.Equal(RecycleStatus.Refused, fileResult.Status);
        Assert.Contains("archivos individuales", fileResult.Detail, StringComparison.Ordinal);
        Assert.Equal(RecycleStatus.Refused, folderResult.Status);
        Assert.Contains("rutas canónicas de carpetas", folderResult.Detail, StringComparison.Ordinal);
        Assert.Equal(before, Tree(Root));

        bool Deny() { called = true; return false; }
    }

    private static void ChangeRecycleFixture(PermanentFolderFixture fixture, string change)
    {
        switch (change)
        {
            case "membership": Write(Path.Combine(fixture.Target, "keep.txt"), "A newly added synthetic file."); break;
            case "payload": File.AppendAllText(Path.Combine(fixture.Target, AssetsName), "\n"); break;
            case "identity":
                var previous = fixture.Target + "-original";
                Directory.Move(fixture.Target, previous);
                Directory.CreateDirectory(fixture.Target);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(fixture.Target, Path.GetFileName(file)));
                break;
            case "git":
                Write(Path.Combine(Path.GetDirectoryName(fixture.Project)!, ".git", "index.lock"), "Pending fixture update.");
                break;
            case "policy": Write(fixture.Settings, """{"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}"""); break;
            case "protection":
                Write(fixture.Settings, System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { fixture.Target }
                }));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    private static Task<RecycleResult> Reply(RecycleStatus status) => Task.FromResult(new RecycleResult(status,
        "Synthetic transport result."));

    private sealed class RecycleReviewClock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}

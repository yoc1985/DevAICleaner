using DevAICleaner.Core;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.ManualSelection;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.ManualSelection;

public sealed class ManualSelectionTests : Fixture
{
    private string Settings => Path.Combine(Root, "Preferences");
    private ScanProtectionContext Host => new(Temp, [], Path.Combine(Settings, "settings.json"));
    private WindowsScanner Picker(Action? beforeFinalChecks = null) =>
        new(Host) { BeforeManualFileFinalChecks = beforeFinalChecks };
    private string Folder(string relative = @"Parent\Work") =>
        Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;

    [Fact]
    public async Task EmptyCompleteAllowsOneUnclassifiedFileOnlyAsReadOnlyEvidence()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var scan = await scope.ScanAsync();
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Assert.Empty(scan.Items);
        var file = Path.Combine(scope.Selection.Path, "drawing.data");
        Write(file, "synthetic");
        var filesBefore = Directory.GetFileSystemEntries(scope.Selection.Path);
        var prefsBefore = Directory.GetFileSystemEntries(Settings);
        var registryBefore = File.ReadAllBytes(Path.Combine(Settings, "approved-roots.json"));

        var picked = Evidence(await Check(scanner, scan, file));

        Assert.Same(scan, picked.Observation);
        Assert.Same(scope.Selection, picked.Source);
        Assert.Equal(file, picked.FullPath);
        Assert.Equal(Path.GetPathRoot(file), picked.Ancestors[0].Name);
        Assert.Equal("Work", picked.Ancestors[^1].Name);
        Assert.Equal(scope.Selection.Entry.Identity, picked.Ancestors[^1].Identity);
        Assert.Equal(picked.Ancestors[0].Identity.VolumeId, picked.Metadata.Identity.VolumeId);
        Assert.All(picked.Ancestors, component => Assert.Equal(picked.Metadata.Identity.VolumeSerial, component.Identity.VolumeSerial));
        Assert.Equal(9L, picked.Metadata.Length);
        Assert.Equal(1u, picked.Metadata.LinkCount);
        Assert.True(picked.Metadata.ChangeFileTime > 0);
        Assert.Equal(filesBefore, Directory.GetFileSystemEntries(scope.Selection.Path));
        Assert.Equal(prefsBefore, Directory.GetFileSystemEntries(Settings));
        Assert.Equal(registryBefore, File.ReadAllBytes(Path.Combine(Settings, "approved-roots.json")));
        Assert.Equal("synthetic", File.ReadAllText(file));
        Assert.Empty(scan.Items);
    }

    [Fact]
    public async Task OnlyExactLatestSavedObservationNotPreviewForeignOrOrdinaryScan()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "drawing.data");
        Write(file, "synthetic");
        var ordinary = await scanner.ScanManualAsync(scope.Plan);
        Assert.Equal(ScanStatus.Complete, ordinary.Status);
        Refused(await Check(scanner, ordinary, file), SkipReason.IncompleteScan);
        var first = await scope.ScanAsync();
        Refused(await Check(Picker(), first, file), SkipReason.IncompleteScan);
        var copy = new ScanResult(first.Status, first.Items, first.Omissions, first.Progress, first.EstimatedBytes);
        Refused(await Check(scanner, copy, file), SkipReason.IncompleteScan);
        // A scope preview doesn't publish a scan or retire its existing observation.
        Assert.NotNull((await scanner.PrepareManualAsync(Request(scope.Selection.Path))).Plan);
        Evidence(await Check(scanner, first, file));
        var renewed = await scope.ScanAsync();
        Refused(await Check(scanner, first, file), SkipReason.IncompleteScan);
        Evidence(await Check(scanner, renewed, file));
        await scanner.ScanManualAsync(scope.Plan);
        Refused(await Check(scanner, renewed, file), SkipReason.IncompleteScan);
    }

    [Fact]
    public async Task PartialCancelledAndRetiredGenerationsCannotPublishEvidence()
    {
        var scanner = Picker();
        var folder = Folder();
        var file = Path.Combine(folder, "file.data");
        Write(file, "fixture");
        Write(Path.Combine(folder, "extra.data"), "fixture");
        var scope = await ApproveAsync(scanner, folder, new ScanLimits(1, 10, TimeSpan.FromSeconds(15)));
        var partial = await scope.ScanAsync();
        Assert.Equal(ScanStatus.Partial, partial.Status);
        Refused(await Check(scanner, partial, file), SkipReason.IncompleteScan);
        var plan = Plan(await scanner.PrepareManualAsync(Request(folder)));
        scope = scope with { Plan = plan };
        using var generation = new CancellationTokenSource();
        var complete = await scope.ScanAsync(generation.Token);
        Evidence(await Check(scanner, complete, file));
        generation.Cancel();
        Refused(await Check(scanner, complete, file), SkipReason.Cancelled);
        var cancelled = await scope.ScanAsync(generation.Token);
        Assert.Equal(ScanStatus.Cancelled, cancelled.Status);
        Refused(await Check(scanner, cancelled, file), SkipReason.IncompleteScan);
        Evidence(await Check(scanner, await scope.ScanAsync(), file));
    }

    [Fact]
    public async Task MultiSelectionDoesNotBecomeSavedScopeByDeduplication()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var folder = scope.Selection.Path;
        var file = Path.Combine(folder, "file.data");
        Write(file, "fixture");
        var multiple = Plan(await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders,
            [folder, Folder(@"Parent\Work\Child")])));
        var result = await scanner.ScanApprovedRootManualAsync(multiple, scope.Registry, scope.Selection);
        Refused(await Check(scanner, result, file), SkipReason.IncompleteScan);
    }

    [Fact]
    public async Task RevocationAndReapprovalAtSamePathDoNotRebindOldObservation()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        var removed = Ready(scope.Registry.Revoke(scope.Snapshot, Assert.Single(scope.Snapshot.Rows), ScanSettings.Default));
        Refused(await Check(scanner, scan, file), SkipReason.InvalidRoot);
        var added = Ready(scope.Registry.Approve(removed, scope.Selection.Path, ScanSettings.Default));
        var again = Use(scope.Registry, added);
        Assert.NotEqual(scope.Selection.Entry, again.Entry);
        Refused(await Check(scanner, scan, file), SkipReason.InvalidRoot);
        Evidence(await Check(scanner, await (scope with { Selection = again }).ScanAsync(), file));
    }

    [Fact]
    public async Task UnrelatedRegistryEditKeepsTheExactSavedEntry()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        Ready(scope.Registry.Approve(scope.Snapshot, Folder("Other"), ScanSettings.Default));
        Evidence(await Check(scanner, scan, file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedRootOrAncestorAtSamePathIsNotThePreparedChain(bool preserveApprovedRoot)
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var folder = scope.Selection.Path;
        var scan = await scope.ScanAsync();
        if (preserveApprovedRoot)
        {
            var parent = Path.GetDirectoryName(folder)!;
            var moved = Path.Combine(Root, "Moved");
            Directory.Move(parent, moved);
            Directory.CreateDirectory(parent);
            Directory.Move(Path.Combine(moved, "Work"), folder);
            Assert.True(scope.Registry.Verify(scope.Selection, ScanSettings.Default));
        }
        else
        {
            Directory.Move(folder, Path.Combine(Root, "Moved"));
            Directory.CreateDirectory(folder);
        }
        var file = Path.Combine(folder, "file.data");
        Write(file, "fixture");
        Refused(await Check(scanner, scan, file), preserveApprovedRoot ? SkipReason.ObjectChanged : SkipReason.InvalidRoot);
    }

    [Fact]
    public async Task UnavailableRegistryAndPolicyFailClosed()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        using (new FileStream(Path.Combine(Settings, "approved-roots.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Refused(await Check(scanner, scan, file), SkipReason.InvalidRoot);
        Write(Path.Combine(Settings, "detection-catalog.json"), "{invalid");
        Refused(await Check(scanner, scan, file), SkipReason.SettingsUnavailable);
    }

    [Fact]
    public async Task CurrentSessionAndStoredRestrictionsMustMatchTheReviewedPolicy()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        var restricted = ScanSettings.FromRestrictions([], [file]);
        Refused(await scanner.CheckManualFileAsync(scan, file, restricted), SkipReason.ProtectionUnavailable);
        var store = new DetectionCatalogStore(Settings);
        var initial = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.NotNull(store.Save(initial, initial.Catalog.WithAdditionalProtectedPaths([file])).Snapshot);
        Refused(await Check(scanner, scan, file), SkipReason.ProtectionUnavailable);

        var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        var reviewed = Plan(await scanner.PrepareCatalogManualAsync(Request(scope.Selection.Path), current.Catalog));
        Refused(await Check(scanner, await (scope with { Plan = reviewed }).ScanAsync(), file), SkipReason.ProtectedPath);
    }

    [Theory]
    [InlineData(@"..\Other\file.data")]
    [InlineData(@"Child\file.data")]
    [InlineData(@"File.data:extra")]
    [InlineData(@"File.data\")]
    [InlineData(@"FILE~1.DAT")]
    [InlineData(@"file.data")]
    [InlineData(@"File.data.")]
    public async Task NoAliasesStreamsNestedOrNoncanonicalTargetPaths(string suffix)
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "File.data");
        Write(file, "fixture");
        Write(Path.Combine(scope.Selection.Path, "Child", "file.data"), "fixture");
        var scan = await scope.ScanAsync();
        Refused(await Check(scanner, scan, Path.Combine(scope.Selection.Path, suffix)), SkipReason.AmbiguousPath);
    }

    [Theory]
    [InlineData(@"obj")]
    [InlineData(@"obj\Work")]
    public async Task ObjAndItsDescendantsStayExcludedEvenAfterComplete(string relative)
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder(relative));
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Refused(await Check(scanner, scan, file), SkipReason.OutsideRuleScope);
    }

    [Fact]
    public async Task ProtectionOfTheLeafIsIndependentOfThePreparedRoot()
    {
        var folder = Folder();
        var inherited = Path.Combine(folder, "local.data");
        var sessionFile = Path.Combine(folder, "drawing.data");
        var named = Path.Combine(folder, ".env.local");
        Write(inherited, "fixture");
        Write(sessionFile, "fixture");
        Write(named, "fixture");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [inherited], Path.Combine(Settings, "settings.json")));
        var session = ScanSettings.FromRestrictions([], [sessionFile]);
        var scope = await ApproveAsync(scanner, folder, session: session);
        var scan = await scope.ScanAsync();
        Refused(await scanner.CheckManualFileAsync(scan, inherited, session), SkipReason.ProtectedPath);
        Refused(await scanner.CheckManualFileAsync(scan, sessionFile, session), SkipReason.ProtectedPath);
        Refused(await scanner.CheckManualFileAsync(scan, named, session), SkipReason.ProtectedPath);
        Refused(await scanner.CheckManualFileAsync(scan, Path.GetPathRoot(folder)!, session), SkipReason.AmbiguousPath);
    }

    [Fact]
    public async Task SettingsAndTempRemainExcludedEvenWhenTheSavedParentContainsThem()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Root);
        var scan = await scope.ScanAsync();
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Refused(await Check(scanner, scan, Settings), SkipReason.ProtectedPath);
        Refused(await Check(scanner, scan, Temp), SkipReason.ProtectedPath);
    }

    [Theory]
    [InlineData("directory", SkipReason.UnsafeFile)]
    [InlineData("hidden", SkipReason.UnsafeFile)]
    [InlineData("reparse", SkipReason.ReparsePoint)]
    [InlineData("named stream", SkipReason.UnsafeFile)]
    [InlineData("locked", SkipReason.AccessDenied)]
    [InlineData("absent", SkipReason.ObjectUnavailable)]
    public async Task OnlyOrdinaryAccessibleLeavesWithUnambiguousMetadata(string condition, SkipReason reason)
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var scan = await scope.ScanAsync();
        var file = Path.Combine(scope.Selection.Path, "file.data");
        using var locked = MakeLeaf();
        Refused(await Check(scanner, scan, file), reason);

        FileStream? MakeLeaf()
        {
            switch (condition)
            {
                case "directory": Directory.CreateDirectory(file); break;
                case "hidden": Write(file, "fixture"); File.SetAttributes(file, FileAttributes.Hidden); break;
                case "reparse":
                    var outside = Path.Combine(Root, "outside.data");
                    Write(outside, "unrelated");
                    File.CreateSymbolicLink(file, outside);
                    break;
                case "named stream": Write(file, "fixture"); Write(file + ":extra", "fixture"); break;
                case "locked": Write(file, "fixture"); return new(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            return null;
        }
    }

    [Fact]
    public async Task LegacyPickerRefusesAncestorGitMarker()
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "novel.data");
        Write(file, "synthetic");
        var scan = await scope.ScanAsync();
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(scope.Selection.Path)!, ".GIT"));
        Refused(await Check(scanner, scan, file), SkipReason.GitMetadata);
        Assert.Equal("synthetic", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("directory", false, SkipReason.GitMetadata)]
    [InlineData("pointer", true, SkipReason.GitMetadata)]
    [InlineData("locked", true, SkipReason.GitUnverified)]
    [InlineData("reparse", true, SkipReason.GitUnverified)]
    [InlineData("bare", true, SkipReason.GitMetadata)]
    [InlineData("admin", true, SkipReason.GitMetadata)]
    public async Task GitProbesReachAboveScopeAndDoNotFollowPointers(string shape, bool above, SkipReason reason)
    {
        var scanner = Picker();
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        var scan = await scope.ScanAsync();
        var ancestor = above ? Path.GetDirectoryName(scope.Selection.Path)! : scope.Selection.Path;
        var marker = Path.Combine(ancestor, ".GIT");
        using var locked = MakeMarker();
        Refused(await Check(scanner, scan, file), reason);
        Assert.Equal("fixture", File.ReadAllText(file));

        FileStream? MakeMarker()
        {
            switch (shape)
            {
                case "directory": Directory.CreateDirectory(marker); break;
                case "pointer": Write(marker, @"gitdir: ..\does-not-exist"); break;
                case "locked": Write(marker, "fixture"); return new(marker, FileMode.Open, FileAccess.Read, FileShare.None);
                case "reparse": File.CreateSymbolicLink(marker, file); break;
                case "bare":
                    Write(Path.Combine(ancestor, "HEAD"), "ref: refs/heads/main");
                    Directory.CreateDirectory(Path.Combine(ancestor, "objects"));
                    break;
                case "admin": Write(Path.Combine(ancestor, "commondir"), "../unobserved"); break;
            }
            return null;
        }
    }

    [Theory]
    [InlineData("pick cancellation", SkipReason.Cancelled)]
    [InlineData("generation cancellation", SkipReason.Cancelled)]
    [InlineData("new scan", SkipReason.IncompleteScan)]
    [InlineData("external revocation", SkipReason.InvalidRoot)]
    [InlineData("marker", SkipReason.GitUnverified)]
    [InlineData("deadline", SkipReason.ElapsedLimit)]
    public async Task InFlightAuthorityOrFilesystemLossPublishesNoLateEvidence(string change, SkipReason failure)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = Picker(() =>
        {
            reached.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        });
        var scope = await ApproveAsync(scanner, Folder());
        var file = Path.Combine(scope.Selection.Path, "file.data");
        Write(file, "fixture");
        using var generation = new CancellationTokenSource();
        using var pick = new CancellationTokenSource();
        var scan = await scope.ScanAsync(generation.Token);
        var checking = scanner.CheckManualFileAsync(scan, file, ScanSettings.Default, pick.Token);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (change == "new scan")
            {
                var busy = await scope.ScanAsync();
                Assert.Equal(ScanStatus.Refused, busy.Status);
                Assert.Equal(1, busy.Omissions[SkipReason.ScanBusy]);
            }
            else if (change == "external revocation")
                Ready(scope.Registry.Revoke(scope.Snapshot, Assert.Single(scope.Snapshot.Rows), ScanSettings.Default));
            else if (change == "marker")
                Write(Path.Combine(scope.Selection.Path, ".git"), "gitdir: never-follow");
            else
            {
                if (change == "pick cancellation")
                    pick.Cancel();
                else if (change == "generation cancellation")
                    generation.Cancel();
                Refused(await checking.WaitAsync(TimeSpan.FromSeconds(8)), failure);
                var busy = await scanner.PrepareManualAsync(Request(scope.Selection.Path));
                Assert.Equal(SkipReason.ScanBusy, busy.Failure);
            }
        }
        finally
        {
            release.TrySetResult();
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Refused(await checking, failure);
        Assert.Equal("fixture", File.ReadAllText(file));
    }

    [Fact]
    public async Task UnrelatedSiblingCreatedBetweenChecksDoesNotInvalidateLocalGitEvidence()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = Picker(() =>
        {
            reached.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        });
        var scope = await ApproveAsync(scanner, Folder());
        var scan = await scope.ScanAsync();
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Assert.Empty(scan.Items);
        var file = Path.Combine(scope.Selection.Path, "drawing.data");
        Write(file, "fixture");
        var checking = Check(scanner, scan, file);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Another fixture adds a sibling of the approved root to our shared ancestor.
            Folder(@"Parent\OtherFixture");
        }
        finally
        {
            release.TrySetResult();
            if (scanner.ActiveRead is { } worker)
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var evidence = Evidence(await checking);
        Assert.Same(scan, evidence.Observation);
        Assert.Same(scope.Selection, evidence.Source);
        Assert.Equal(file, evidence.FullPath);
        Assert.Equal("fixture", File.ReadAllText(file));
    }

    [Fact]
    public async Task HeldLeafCannotBeSubstitutedAndLaterPickSeesNewFileIdentity()
    {
        var folder = Folder();
        var file = Path.Combine(folder, "file.data");
        var original = Path.Combine(folder, "original.data");
        Write(file, "fixture");
        var observeSharing = true;
        var scanner = Picker(() =>
        {
            if (observeSharing)
                Assert.Throws<IOException>(() => File.Move(file, original));
        });
        var scope = await ApproveAsync(scanner, folder);
        var scan = await scope.ScanAsync();
        var first = Evidence(await Check(scanner, scan, file));
        observeSharing = false;
        File.Move(file, original);
        Write(file, "fixture");
        var second = Evidence(await Check(scanner, scan, file));
        Assert.NotEqual(first.Metadata.Identity, second.Metadata.Identity);
        Assert.Equal("fixture", File.ReadAllText(file));
        Assert.Equal("fixture", File.ReadAllText(original));
    }

    private async Task<SavedScope> ApproveAsync(WindowsScanner scanner, string folder, ScanLimits? limits = null,
        ScanSettings? session = null)
    {
        var registry = new ApprovedRootRegistry(Settings, Host);
        var empty = Ready(registry.Open(ScanSettings.Default));
        var saved = Ready(registry.Approve(empty, folder, ScanSettings.Default));
        var plan = Plan(await scanner.PrepareManualAsync(Request(folder, limits, session)));
        return new(scanner, registry, saved, Use(registry, saved), plan);
    }

    private static ManualScanRequest Request(string folder, ScanLimits? limits = null, ScanSettings? session = null) =>
        new(CleanMode.AiDev, ManualScopeKind.Folders, [folder], session, limits);

    private static ManualScanPlan Plan(ManualScanPreparation preparation)
    {
        Assert.Equal(ScanStatus.Complete, preparation.Status);
        return Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
    }

    private static ApprovedRootSnapshot Ready(ApprovedRootResult result)
    {
        Assert.Equal(ApprovedRootStatus.Ready, result.Status);
        return Assert.IsType<ApprovedRootSnapshot>(result.Snapshot);
    }

    private static ApprovedRootSelection Use(ApprovedRootRegistry registry, ApprovedRootSnapshot saved) =>
        Assert.IsType<ApprovedRootSelection>(registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default));

    private static Task<ManualFileCheck> Check(WindowsScanner scanner, ScanResult scan, string path) =>
        scanner.CheckManualFileAsync(scan, path, ScanSettings.Default);

    private static ManualFileEvidence Evidence(ManualFileCheck result)
    {
        Assert.Null(result.Failure);
        return Assert.IsType<ManualFileEvidence>(result.Evidence);
    }

    private static void Refused(ManualFileCheck result, SkipReason expected)
    {
        Assert.Null(result.Evidence);
        Assert.Equal(expected, result.Failure);
    }

    private sealed record SavedScope(WindowsScanner Scanner, ApprovedRootRegistry Registry, ApprovedRootSnapshot Snapshot,
        ApprovedRootSelection Selection, ManualScanPlan Plan)
    {
        internal Task<ScanResult> ScanAsync(CancellationToken generation = default) =>
            Scanner.ScanApprovedRootManualAsync(Plan, Registry, Selection, generation);
    }
}

using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.ScopeSelection;

public sealed class ManualMountInventoryTests : Fixture
{
    [Theory]
    [InlineData("absent")]
    [InlineData("different")]
    [InlineData("failed")]
    [InlineData("unknown")]
    public async Task WholePcReportsMountWithoutAVerifiedRepresentative(string mapping)
    {
        var file = TempFile(@"allowed\old.tmp");
        var allowed = Path.GetDirectoryName(file)!;
        var protectedFolder = Directory.CreateDirectory(Path.Combine(Temp, "excluded")).FullName;
        var observed = Assert.Single((await Scanner().ScanAsync(General(allowed))).Items);
        var differentId = Guid.Parse("ead4871e-774f-49b0-805f-21cb2ec4a200");
        if (differentId == observed.Identity.VolumeId)
            differentId = Guid.Parse("22c94560-46ae-47cd-8b48-8087338391b6");

        ManualVolume[] drives = mapping switch
        {
            "different" or "unknown" => [new(@"X:\", allowed)],
            "failed" => [new(@"Y:\", allowed), new(@"X:\", protectedFolder)],
            _ => [new(@"Y:\", allowed)]
        };
        var volumeName = mapping == "unknown" ? "Unknown mounted volume" : Native.VolumePath(differentId);
        var mount = new ManualMountedVolume(volumeName, mapping == "unknown" ? null : differentId, [@"X:\", @"Y:\mount\"]);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [protectedFolder]), new TestClock(Now),
            () => new ManualVolumeSnapshot(drives, [mount]));

        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));

        Assert.Equal(ScanStatus.Partial, preview.Status);
        Assert.Equal(allowed, Assert.Single(preview.Roots, root => root.SearchPath is not null).SearchPath);
        Assert.Contains(preview.Roots, root => root.Selection.Contains(volumeName, StringComparison.Ordinal)
            && root.SearchPath is null && root.Omission == SkipReason.UnsupportedVolume);
        Assert.Contains(preview.Roots, root => root.Selection.StartsWith(@"Y:\mount\", StringComparison.Ordinal)
            && root.SearchPath is null && root.Omission == SkipReason.UnsupportedVolume);
        if (mapping == "failed")
            Assert.Contains(preview.Roots, root => root.Selection == @"X:\" && root.Omission == SkipReason.ProtectedPath);

        var result = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(preview.Plan));
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(file, Assert.Single(result.Items).FullPath);
        Assert.Equal(1, result.EntriesVisited);
        Assert.Equal(2, result.Omissions[SkipReason.UnsupportedVolume]);
    }

    [Fact]
    public async Task WholePcSuppressesRepresentedMountAndPreservesOrdinaryDuplicateRoots()
    {
        var file = TempFile("old.tmp");
        var observed = Assert.Single((await Scanner().ScanAsync(General(Temp))).Items);
        var id = observed.Identity.VolumeId;
        var mount = new ManualMountedVolume(Native.VolumePath(id), id, [@"X:\", @"Y:\mount\"]);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), new TestClock(Now),
            () => new ManualVolumeSnapshot([new(@"X:\", Temp), new(@"Y:\", Temp)], [mount]));

        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));

        Assert.Equal(ScanStatus.Complete, preview.Status);
        Assert.Equal(2, preview.Roots.Length);
        Assert.Contains(preview.Roots, root => root.Selection == @"X:\" && root.SearchPath == Temp && root.Omission is null);
        Assert.Contains(preview.Roots, root => root.Selection == @"Y:\" && root.Omission == SkipReason.DuplicateRoot);
        var result = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(preview.Plan));
        Assert.Equal(ScanStatus.Complete, result.Status);
        Assert.Equal(file, Assert.Single(result.Items).FullPath);
        Assert.Equal(SkipReason.DuplicateRoot, Assert.Single(result.Omissions).Key);
    }

    [Fact]
    public async Task AnAmbiguousProcessLetterCannotRepresentMountMetadata()
    {
        var fixture = TempFile(@"allowed\old.tmp");
        var allowed = Path.GetDirectoryName(fixture)!;
        var one = Directory.CreateDirectory(Path.Combine(Temp, "one")).FullName;
        var two = Directory.CreateDirectory(Path.Combine(Temp, "two")).FullName;
        var observed = Assert.Single((await Scanner().ScanAsync(General(allowed))).Items);
        var id = observed.Identity.VolumeId;
        var mount = new ManualMountedVolume(Native.VolumePath(id), id, [@"X:\"]);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), new TestClock(Now),
            () => new ManualVolumeSnapshot([new(@"X:\", one), new(@"x:\", two)], [mount]));

        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));

        Assert.Equal(ScanStatus.Refused, preview.Status);
        Assert.Null(preview.Plan);
        Assert.Equal(2, preview.Roots.Count(root => root.Omission == SkipReason.AmbiguousPath));
        Assert.Contains(preview.Roots, root => root.Selection.Contains(mount.VolumeName, StringComparison.Ordinal)
            && root.SearchPath is null && root.Omission == SkipReason.UnsupportedVolume);
    }

    [Fact]
    public async Task UnknownMountWithoutUsablePathsIsReportedByItsInventoryName()
    {
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), new TestClock(Now),
            () => new ManualVolumeSnapshot([], [new("Unknown mounted volume", null, [])]));

        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));

        Assert.Equal(ScanStatus.Refused, preview.Status);
        Assert.Null(preview.Plan);
        Assert.Equal(new ManualRootSelection("Unknown mounted volume", null, SkipReason.UnsupportedVolume),
            Assert.Single(preview.Roots));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MountMetadataCannotOverflowTheBoundedPreview(bool tooManyVolumes)
    {
        var mounts = tooManyVolumes
            ? Enumerable.Range(1, 129).Select(index => new ManualMountedVolume($"Volume {index}", null, [])).ToArray()
            : [new ManualMountedVolume("Mounted volume", null,
                Enumerable.Range(1, 129).Select(index => $@"X:\Mount{index}\").ToArray())];
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, []), new TestClock(Now),
            () => new ManualVolumeSnapshot([new(@"Y:\", Temp)], mounts));

        var preview = await scanner.PrepareManualAsync(new(CleanMode.General, ManualScopeKind.WholeComputer));

        Assert.Equal(ScanStatus.Refused, preview.Status);
        Assert.Null(preview.Plan);
        Assert.Equal(SkipReason.TraversalCapacity, preview.Failure);
        Assert.Empty(preview.Roots);
    }
}

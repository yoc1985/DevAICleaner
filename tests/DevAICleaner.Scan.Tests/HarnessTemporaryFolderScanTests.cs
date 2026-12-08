using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class HarnessTemporaryFolderScanTests : Fixture
{
    private static readonly DateTimeOffset Cutoff = Now.AddDays(-1);

    [Fact]
    public async Task ReturnsOnlyDirectChildTreesWithNonemptyFileSetsAtOrBeforeTheCutoff()
    {
        TempFile(@"stale\one.tmp", Cutoff);
        TempFile(@"stale\deep\two.tmp", Cutoff.AddSeconds(-1));
        TempFile(@"mixed\old.tmp", Cutoff);
        TempFile(@"mixed\deep\new.tmp", Cutoff.AddSeconds(1));
        TempFile("loose.tmp", Cutoff);
        Directory.CreateDirectory(Path.Combine(Temp, "empty", "deep"));

        var result = await Service().InspectAsync(Temp, Cutoff);

        Assert.Equal(ScanStatus.Complete, result.Status);
        var folder = Assert.Single(result.Folders);
        Assert.Equal(Path.Combine(Temp, "stale"), folder.FullPath);
        Assert.Equal(Cutoff, folder.NewestWriteTimeUtc);
        Assert.Equal(2, folder.FileCount);
    }

    [Fact]
    public async Task NamedAndPhysicallyBoundProtectionsAndUnreadableEntriesRejectTheEntireUnit()
    {
        TempFile(@"good\old.tmp");
        TempFile(@"named\old.tmp");
        TempFile(@"named\sessions\old.tmp");
        TempFile(@"bound\old.tmp");
        TempFile(@"bound\nested\old.tmp");
        TempFile(@"hidden\old.tmp");
        var hidden = TempFile(@"hidden\excluded.tmp");
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        TempFile(@"locked\old.tmp");
        using var locked = File.Open(TempFile(@"locked\exclusive.tmp"), FileMode.Open, FileAccess.Read, FileShare.None);
        var service = Service(Path.Combine(Temp, "bound", "nested"));

        var result = await service.InspectAsync(Temp, Cutoff);

        Assert.Equal(Path.Combine(Temp, "good"), Assert.Single(result.Folders).FullPath);
        Assert.Equal(4, result.UnverifiedFolders);
        var protectedRoot = await service.InspectAsync(Path.Combine(Temp, "bound", "nested"), Cutoff);
        Assert.Equal(ScanStatus.Refused, protectedRoot.Status);
        Assert.Equal(SkipReason.ProtectedPath, protectedRoot.Reason);
    }

    [Fact]
    public async Task OutsideTempRequiresExplicitRootAndStillRefusesProfileAndUnsafeAncestors()
    {
        var allowed = Path.Combine(Root, "tool-temporaries");
        var file = Path.Combine(allowed, "unit", "old.tmp");
        Write(file, "synthetic");
        File.SetLastWriteTimeUtc(file, Cutoff.UtcDateTime);
        var profile = Path.Combine(Root, "fixture-profile");
        var deep = Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "tool")).FullName;
        var hidden = Directory.CreateDirectory(Path.Combine(Root, "hidden")).FullName;
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        var hiddenDescendant = Directory.CreateDirectory(Path.Combine(hidden, "tool")).FullName;
        var service = Service(profile);

        Assert.Equal(Path.Combine(allowed, "unit"), Assert.Single((await service.InspectAsync(allowed, Cutoff)).Folders).FullPath);
        Assert.Equal(SkipReason.ProtectedPath, (await service.InspectAsync(deep, Cutoff)).Reason);
        Assert.Equal(SkipReason.UnsafeFile, (await service.InspectAsync(hiddenDescendant, Cutoff)).Reason);
        Assert.Equal(SkipReason.InvalidRoot, (await service.InspectAsync(Path.GetPathRoot(allowed)!, Cutoff)).Reason);
    }

    [Fact]
    public async Task CapacityAndCancellationNeverPublishAnIncompleteSearch()
    {
        TempFile(@"tree\one.tmp");
        TempFile(@"tree\two.tmp");
        var limited = new HarnessTemporaryFolderScan(new ScanProtectionContext(Temp, []),
            new ScanLimits(2, 10, TimeSpan.FromSeconds(5)));

        var partial = await limited.InspectAsync(Temp, Cutoff);
        Assert.Empty(partial.Folders);
        Assert.Equal(ScanStatus.Partial, partial.Status);
        Assert.Equal(SkipReason.EntryLimit, partial.Reason);

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().InspectAsync(Temp, Cutoff, cancellationToken: stop.Token));
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("edited-at-cutoff")]
    [InlineData("same-name-replacement")]
    [InlineData("directory-stream")]
    public async Task ChangedNestedEntriesAreUnverifiedWithoutWithholdingAnUnchangedSibling(string change)
    {
        var target = TempFile(@"changed\deep\old.tmp", Cutoff);
        TempFile(@"unchanged\deep\old.tmp", Cutoff);
        var backup = Directory.CreateDirectory(Path.Combine(Root, "backup")).FullName;
        var scanner = new HarnessTemporaryFolderScan(new ScanProtectionContext(Temp, []), null, () =>
        {
            switch (change)
            {
                case "newer":
                    File.SetLastWriteTimeUtc(target, Cutoff.AddSeconds(1).UtcDateTime);
                    break;
                case "edited-at-cutoff":
                    File.AppendAllText(target, "edited in place");
                    File.SetLastWriteTimeUtc(target, Cutoff.UtcDateTime);
                    break;
                case "same-name-replacement":
                    File.Move(target, Path.Combine(backup, "original.tmp"));
                    TempFile(@"changed\deep\old.tmp", Cutoff);
                    break;
                case "directory-stream":
                    File.WriteAllText(Path.GetDirectoryName(target)! + ":fixture", "New directory stream.");
                    break;
            }
        });

        var result = await scanner.InspectAsync(Temp, Cutoff);

        Assert.Equal(ScanStatus.Complete, result.Status);
        var folder = Assert.Single(result.Folders);
        Assert.Equal(Path.Combine(Temp, "unchanged"), folder.FullPath);
        Assert.Equal(Cutoff, folder.NewestWriteTimeUtc);
        Assert.Equal(1, folder.FileCount);
        Assert.Equal(1, result.UnverifiedFolders);
    }

    [Fact]
    public async Task EntryBudgetAlsoCoversRecheckAndWithholdsAlreadyRecheckedFolders()
    {
        TempFile(@"first\old.tmp");
        TempFile(@"second\old.tmp");
        // Four entries for initial observation, then room for only one tree in the recheck.
        var scanner = new HarnessTemporaryFolderScan(new ScanProtectionContext(Temp, []),
            new ScanLimits(6, 10, TimeSpan.FromSeconds(5)));

        var result = await scanner.InspectAsync(Temp, Cutoff);

        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(SkipReason.EntryLimit, result.Reason);
        Assert.Empty(result.Folders);
    }

    [Fact]
    public async Task LinksAndAlternateStreamsDisqualifyTheWholeTree()
    {
        TempFile(@"good\old.tmp");
        TempFile(@"with-stream\old.tmp");
        var stream = TempFile(@"with-stream\other.tmp");
        File.WriteAllText(stream + ":fixture", "Synthetic alternate stream.");
        File.SetLastWriteTimeUtc(stream, Cutoff.UtcDateTime);
        TempFile(@"with-link\old.tmp");
        var outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        var link = Path.Combine(Temp, "with-link", "junction");
        Directory.CreateSymbolicLink(link, outside);

        var result = await Service().InspectAsync(Temp, Cutoff);
        Assert.Equal(Path.Combine(Temp, "good"), Assert.Single(result.Folders).FullPath);
        Assert.Equal(2, result.UnverifiedFolders);
        Assert.Equal(SkipReason.ReparsePoint, (await Service().InspectAsync(link, Cutoff)).Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("incomplete")]
    [InlineData(@"incomplete\deep")]
    public async Task DirectoryWithAlternateDataCannotQualifyAsFullyObserved(string relative)
    {
        var good = TempFile(@"good\old.txt", Cutoff);
        TempFile(@"incomplete\deep\old.txt", Cutoff);
        var stream = Path.Combine(Temp, relative) + ":fixture";
        File.WriteAllText(stream, "Synthetic directory stream.");

        var result = await Service().InspectAsync(Temp, Cutoff);

        Assert.Equal("Synthetic directory stream.", File.ReadAllText(stream));
        if (relative.Length == 0)
        {
            Assert.Equal(ScanStatus.Refused, result.Status);
            Assert.Empty(result.Folders);
        }
        else
        {
            Assert.Equal(ScanStatus.Complete, result.Status);
            Assert.Equal(Path.GetDirectoryName(good), Assert.Single(result.Folders).FullPath);
            Assert.Equal(1, result.UnverifiedFolders);
        }
    }

    private HarnessTemporaryFolderScan Service(params string[] protectedPaths) =>
        new(new ScanProtectionContext(Temp, protectedPaths));
}

using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.Closeout;

public sealed class CatalogScanTests : Fixture
{
    [Fact]
    public async Task PatternsObserveOnlyFilesInsideScopeMeetingModeAgeDepthAndProtections()
    {
        var old = TempFile(@"selected\first.cache");
        TempFile(@"selected\recent.cache", Now.AddHours(-24));
        TempFile(@"selected\nested\deep.cache");
        TempFile(@"selected\other.txt");
        TempFile(@"selected\exclude\private.cache");
        TempFile(@"unselected\elsewhere.cache");
        TempFile(@"selected\disabled.off");
        var root = Path.GetDirectoryName(old)!;
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "fixture", "*.cache", 24, 1)),
            DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "wrong", "*.txt", 0, 5)),
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "off", "*.off", 0, 5)).WithEnabled(false)
        ]).WithAdditionalProtectedPaths([Path.Combine(root, "exclude")]);
        var scanner = Scanner();
        var plan = await Prepare(scanner, root, catalog);
        var result = await scanner.ScanManualAsync(plan);
        Assert.Equal(ScanStatus.Complete, result.Status);
        var item = Assert.Single(result.Items);
        Assert.Equal(old, item.FullPath);
        Assert.Equal("fixture", item.Rule.Category);
        Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
        Assert.Equal(SkipReason.CustomRuleInspection, item.InspectionReason);
        Assert.Equal(new ScanRevalidation(false, SkipReason.CustomRuleInspection), await scanner.RevalidateManualAsync(plan, item));
        Assert.Contains(SkipReason.ProtectedPath, result.Omissions.Keys);
    }

    [Fact]
    public async Task TypedDirectoryRootNeverAddsScopeAndVerifiedDirectoriesAreReadOnly()
    {
        var path = TempFile(@"selected\cache\file.data");
        var cache = Path.GetDirectoryName(path)!;
        var outside = Path.GetDirectoryName(TempFile(@"other\cache\file.data"))!;
        var root = Path.GetDirectoryName(cache)!;
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryRoot, "folder", outside, 0, 4)),
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryName, "folder", "cache", 0, 1))
        ]);
        var scanner = Scanner();
        var plan = await Prepare(scanner, root, catalog);
        var item = Assert.Single((await scanner.ScanManualAsync(plan)).Items);
        Assert.Equal(cache, item.FullPath);
        Assert.True(item.IsDirectory);
        Assert.Equal(0, item.EstimatedBytes);
        Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
        Assert.False(item.RecyclingAvailable);
    }

    [Fact]
    public async Task OriginalFactoryStillRevalidatesIdentityAndEditedLookalikeDoesNot()
    {
        var path = TempFile("original.tmp");
        var scanner = Scanner();
        var plan = await Prepare(scanner, Temp, DetectionCatalog.Factory);
        var item = Assert.Single((await scanner.ScanManualAsync(plan)).Items);
        Assert.Equal(CandidateKind.StaleUserTemporaryFile, item.Kind);
        Assert.True((await scanner.RevalidateManualAsync(plan, item)).IsCurrent);
        File.Move(path, path + ".fixture-backup");
        TempFile("original.tmp");
        Assert.Equal(new ScanRevalidation(false, SkipReason.SnapshotChanged), await scanner.RevalidateManualAsync(plan, item));

        var original = DetectionCatalog.Factory.ForMode(CleanMode.General).Single();
        var catalog = DetectionCatalog.Factory.WithRules([original.Edit(original.Definition with { Category = "edited" })]);
        var editedPlan = await Prepare(scanner, Temp, catalog);
        var edited = Assert.Single((await scanner.ScanManualAsync(editedPlan)).Items);
        Assert.Equal(CandidateKind.InspectionOnly, edited.Kind);
        Assert.Equal("edited", edited.Rule.Category);
        Assert.False((await scanner.RevalidateManualAsync(editedPlan, edited)).IsCurrent);
    }

    [Fact]
    public async Task DevelopmentMatchesNonFactoryFilesButDoesNotExpandIntoObj()
    {
        var observed = TempFile(@"project\visible.cache");
        TempFile(@"project\obj\omitted.cache");
        var root = Path.GetDirectoryName(observed)!;
        var scanner = Scanner();
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "fixture", "*.cache", 0, 4))]);
        var setup = await scanner.PrepareCatalogManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [root]), catalog);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        var result = await scanner.ScanManualAsync(Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan));
        Assert.Equal(observed, Assert.Single(result.Items).FullPath);
    }

    private static async Task<ManualScanPlan> Prepare(WindowsScanner scanner, string root, DetectionCatalog catalog)
    {
        var setup = await scanner.PrepareCatalogManualAsync(new(CleanMode.General, ManualScopeKind.Folders, [root]), catalog);
        Assert.Equal(ScanStatus.Complete, setup.Status);
        return Assert.IsAssignableFrom<ManualScanPlan>(setup.Plan);
    }
}

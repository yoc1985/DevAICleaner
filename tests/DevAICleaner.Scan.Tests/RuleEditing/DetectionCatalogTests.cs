using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;

namespace DevAICleaner.Scan.Tests.RuleEditing;

public sealed class DetectionCatalogTests
{
    private const string Root = @"X:\CatalogFixture";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly RuleDefinition Pattern =
        new(CleanMode.General, RuleMatchKind.FileNamePattern, "temporary", "sample*.tmp", 24, 2);

    [Fact]
    public void EditAndDuplicateCanNeverRecreateFactoryProvenanceEvenWithIdenticalFields()
    {
        var factory = DetectionCatalog.Factory;
        var original = Assert.Single(factory.ForMode(CleanMode.General));
        Assert.Same(ScanCatalog.Factory.General, original.FactoryRuleForVerification);
        Assert.Null(original.WithEnabled(false).FactoryRuleForVerification);
        Assert.Same(original, original.Edit(original.Definition));
        var edited = original.Edit(original.Definition with { Category = "custom" });
        var reverted = edited.Edit(original.Definition);
        var identical = DetectionRule.Create(original.Definition);
        var duplicate = original.Duplicate();
        Assert.All(new[] { edited, reverted, identical, duplicate }, rule =>
        {
            Assert.Null(rule.FactoryRuleForVerification);
            Assert.NotEqual(original.Id, rule.Id);
            Assert.Equal(RuleScope.SelectedRoots, rule.Scope);
        });
        Assert.Equal(RuleScope.CurrentUserLocalTemp, original.Scope);
        Assert.Equal(RuleScope.DirectParentProjectMarker, Assert.Single(factory.ForMode(CleanMode.AiDev)).Scope);
    }

    [Fact]
    public void PreviewPatternIsCaseInsensitiveAndUsesNameModeAgeAndDepthWithoutFilesystem()
    {
        var rule = DetectionRule.Create(Pattern);
        var catalog = DetectionCatalog.Factory.WithRules([rule]);
        var sample = Sample(Root + @"\sub\SAMPLE42.TMP");
        Assert.Equal(RulePreview.Match, catalog.Preview(rule.Id, sample));
        Assert.Equal(RulePreview.Match, catalog.Preview(rule.Id, sample with { Path = Root + @"\sample.tmp" }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { Mode = CleanMode.AiDev }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { IsDirectory = true }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { Path = Root + @"\xsample.tmp" }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { Path = Root + @"\sample.tmp.bak" }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { Path = Root + @"\a\b\sample.tmp" }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { LastWriteUtc = Now.AddHours(-24) }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rule.Id, sample with { LastWriteUtc = null }));
        Assert.Equal(RulePreview.NoMatch, catalog.WithRules([rule.WithEnabled(false)]).Preview(rule.Id, sample));
        Assert.Null(rule.FactoryRuleForVerification);
    }

    [Fact]
    public void TypedDirectoryRootAndDirectoryNameMatchOnlyWithinExplicitScopeAndProtections()
    {
        var rootRule = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryRoot, "folder",
            Root + @"\logs\", 0, 4));
        var nameRule = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryName, "folder", "logs", 0, 4));
        var catalog = DetectionCatalog.Factory.WithRules([rootRule, nameRule])
            .WithAdditionalProtectedPaths([Root + @"\logs\private"]);
        Assert.Equal(Root + @"\logs", rootRule.Definition.Target);
        Assert.Equal(RulePreview.Match, catalog.Preview(rootRule.Id, Sample(Root + @"\logs\example.log")));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(rootRule.Id, Sample(Root + @"\logs-other\example.log")));
        Assert.Equal(RulePreview.Protected, catalog.Preview(rootRule.Id, Sample(Root + @"\logs\PRIVATE\example.log")));
        Assert.Equal(RulePreview.InvalidSample, catalog.Preview(rootRule.Id, Sample(Root + @"-other\logs")));
        var dir = Sample(Root + @"\LOGS") with { IsDirectory = true, LastWriteUtc = null };
        Assert.Equal(RulePreview.Match, catalog.Preview(nameRule.Id, dir));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(nameRule.Id, dir with { IsDirectory = false }));
        Assert.Throws<ArgumentException>(() => catalog.WithRules([rootRule.Edit(
            rootRule.Definition with { Target = Root + @"\logs\private\inner" })]));
    }

    [Fact]
    public void FactoryPreviewsRequireScopeContextAndAreNotEligibilityChecks()
    {
        var catalog = DetectionCatalog.Factory;
        var temp = Assert.Single(catalog.ForMode(CleanMode.General));
        var dev = Assert.Single(catalog.ForMode(CleanMode.AiDev));
        var sample = Sample(Root + @"\Temp\file.tmp") with { CurrentUserTempRoot = Root + @"\Temp" };
        Assert.Equal(RulePreview.Match, catalog.Preview(temp.Id, sample));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(temp.Id, sample with { CurrentUserTempRoot = null }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(temp.Id, sample with { Path = Root + @"\Temp\.tmp" }));
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(temp.Id, sample with { Path = Root + @"\Other\file.tmp" }));
        var obj = Sample(Root + @"\project\obj") with { Mode = CleanMode.AiDev, IsDirectory = true };
        Assert.Equal(RulePreview.NoMatch, catalog.Preview(dev.Id, obj));
        Assert.Equal(RulePreview.Match, catalog.Preview(dev.Id, obj with { HasDirectParentProjectMarker = true }));
    }

    [Fact]
    public void NewExclusionDisablesOverlappingTypedRootWithoutReactivatingItOnExclusionRemoval()
    {
        var path = Root + @"\private";
        var rule = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryRoot, "folder", path, 0, 3));
        var restricted = DetectionCatalog.Factory.WithRules([rule]).WithAdditionalProtectedPaths([path]);
        Assert.False(Assert.Single(restricted.Rules).Enabled);
        Assert.Empty(restricted.WithAdditionalProtectedPaths([]).ForMode(CleanMode.General));
        Assert.Equal(RulePreview.Protected, restricted.Preview(rule.Id, Sample(path + @"\file.tmp")));
    }

    [Theory]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:\")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"\\host\share\dir")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"\\?\X:\CatalogFixture")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:relative")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:\good\..\escape")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:\GOOD~1\dir")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:\good\NUL.txt")]
    [InlineData(RuleMatchKind.DirectoryRoot, @"X:\file:alternate")]
    [InlineData(RuleMatchKind.DirectoryName, @"a\b")]
    [InlineData(RuleMatchKind.DirectoryName, "di*")]
    [InlineData(RuleMatchKind.FileNamePattern, "*")]
    [InlineData(RuleMatchKind.FileNamePattern, "*.*n")]
    [InlineData(RuleMatchKind.FileNamePattern, "*.t?p")]
    [InlineData(RuleMatchKind.FileNamePattern, @"prefix\*.tmp")]
    [InlineData(RuleMatchKind.FileNamePattern, "x*.tmp ")]
    public void RejectsAmbiguousPathsAndUnboundedOrNonFilenamePatterns(RuleMatchKind kind, string target) =>
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { Kind = kind, Target = target }));

    [Fact]
    public void ValidatesMetadataAndCountsAndCopiesCallerCollections()
    {
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { Mode = (CleanMode)8 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { Kind = (RuleMatchKind)8 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { Category = " " }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { MinAgeHoursExclusive = -1 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { MinAgeHoursExclusive = 87601 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { MaxDepth = 65 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { MaxDepth = -1 }));
        Assert.Throws<ArgumentException>(() => DetectionRule.Create(Pattern with { Target = new string('x', 129) }));
        var rule = DetectionRule.Create(Pattern);
        var factory = DetectionCatalog.Factory;
        Assert.Throws<ArgumentException>(() => factory.WithRules([rule, rule]));
        Assert.Throws<ArgumentException>(() => factory.WithRules(
            Enumerable.Range(0, DetectionCatalog.MaxRules + 1).Select(_ => rule.Duplicate())));
        Assert.Throws<ArgumentException>(() => factory.WithAdditionalProtectedPaths([Root, Root.ToLowerInvariant()]));
        Assert.Throws<ArgumentException>(() => factory.WithAdditionalProtectedPaths(
            Enumerable.Range(0, 257).Select(i => $@"{Root}\{i}")));
        var originalRules = new[] { rule };
        var edited = factory.WithRules(originalRules);
        originalRules[0] = rule.Duplicate();
        Assert.Same(rule, Assert.Single(edited.Rules));
        Assert.Equal(2, factory.Rules.Length);
    }

    private static RuleSample Sample(string path) => new(CleanMode.General, Root, path, false, Now.AddDays(-2), Now);
}

using System.IO;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Desktop.Tests.RuleEditor;

public sealed class RuleEditorTests
{
    [Fact]
    public async Task EditFactoryDefinitionCommitsAsCustomWithoutChangingTheOpenedSnapshot()
    {
        using var fixture = new Fixture();
        var editor = await fixture.OpenAsync();
        var initial = editor.LastValidSnapshot!;
        var row = editor.Rows[0];
        row.Target = "salida";
        row.Category = "dev.local";
        row.Mode = CleanMode.General;
        row.AgeHours = "12";
        row.Depth = "7";
        Assert.Same(initial, editor.AvailableSnapshot);
        Assert.Equal("obj", initial.Catalog.Rules[0].Definition.Target);

        var changes = Observe(editor);
        await editor.SaveAsync();
        var saved = fixture.Read().Catalog.Rules[0];
        Assert.Equal(new RuleDefinition(CleanMode.General, RuleMatchKind.DirectoryName, "dev.local", "salida", 12, 7),
            saved.Definition);
        Assert.False(saved.IsFactory);
        Assert.Null(saved.FactoryRuleForVerification);
        Assert.Collection(changes,
            change => Assert.Equal(RuleEditorChange.Checking, change.Kind),
            change =>
            {
                Assert.Equal(RuleEditorChange.Saved, change.Kind);
                Assert.Same(initial, change.Previous);
                Assert.True(change.Snapshot!.IsSameRevision(fixture.Read()));
                Assert.False(initial.IsSameRevision(change.Snapshot));
            });
    }

    [Fact]
    public async Task RemovingFactoryEntryIsPersisted()
    {
        using var fixture = new Fixture();
        var editor = await fixture.OpenAsync();
        var removed = editor.LastValidSnapshot!.Catalog.Rules[0].Id;
        editor.Selected = editor.Rows[0];
        editor.Remove();
        Assert.Single(editor.Rows);
        Assert.NotNull(editor.Selected);
        await editor.SaveAsync();
        Assert.NotEqual(removed, Assert.Single(fixture.Read().Catalog.Rules).Id);
    }

    [Fact]
    public async Task DuplicatingFactoryEntryCopiesFieldsButNotFactoryIdentityOrScope()
    {
        using var fixture = new Fixture();
        var editor = await fixture.OpenAsync();
        editor.Selected = editor.Rows[0];
        editor.Duplicate();
        await editor.SaveAsync();
        var rules = fixture.Read().Catalog.Rules;
        var original = Assert.Single(rules, rule => rule.IsFactory && rule.Definition.Mode == CleanMode.AiDev);
        var copy = Assert.Single(rules, rule => !rule.IsFactory);
        Assert.Equal(original.Definition, copy.Definition);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(RuleScope.SelectedRoots, copy.Scope);
        Assert.Null(copy.FactoryRuleForVerification);
    }

    [Fact]
    public async Task DisablingFactoryEntryKeepsItListedWithFactoryIdentity()
    {
        using var fixture = new Fixture();
        var editor = await fixture.OpenAsync();
        editor.Rows[0].Enabled = false;
        await editor.SaveAsync();
        editor = await fixture.OpenAsync();
        Assert.Equal(2, editor.Rows.Count);
        Assert.False(editor.Rows[0].Enabled);
        var rule = editor.LastValidSnapshot!.Catalog.Rules[0];
        Assert.True(rule.IsFactory);
        Assert.Null(rule.FactoryRuleForVerification);
    }

    [Fact]
    public async Task RestoreFactoryChangesOnlyTheDraftAndKeepsBothProtectionSetsOnSave()
    {
        using var fixture = new Fixture();
        var inherited = Path.Combine(fixture.Root, "Personal");
        var extra = Path.Combine(fixture.Root, "Exclusion");
        fixture.WriteLegacy(["user_temp_files"], [inherited]);
        var initial = fixture.Read();
        Assert.NotNull(fixture.Store.Save(initial, initial.Catalog.WithRules([]).WithAdditionalProtectedPaths([extra])).Snapshot);
        var editor = await fixture.OpenAsync();
        editor.RestoreFactory();
        Assert.Empty(editor.LastValidSnapshot!.Catalog.Rules);
        Assert.Equal(2, editor.Rows.Count);
        await editor.SaveAsync();
        var catalog = fixture.Read().Catalog;
        Assert.All(catalog.Rules, rule => Assert.True(rule.IsFactory && rule.Enabled));
        Assert.Equal(new[] { inherited, extra }, catalog.ManualProtections.ProtectedPaths);
        Assert.Equal("user_temp_files", Assert.Single(catalog.LegacyRestrictions.DisabledRuleIds));
        Assert.Equal(extra, Assert.Single(catalog.AdditionalProtectedPaths));
    }

    [Theory]
    [InlineData("target", "")]
    [InlineData("target", "**.tmp")]
    [InlineData("target", "?.tmp")]
    [InlineData("category", "")]
    [InlineData("mode", "")]
    [InlineData("kind", "")]
    [InlineData("age", "")]
    [InlineData("age", "87601")]
    [InlineData("depth", "")]
    [InlineData("depth", "65")]
    public async Task InvalidFieldsAreSelectedAndDescribedWithoutSaving(string field, string input)
    {
        using var fixture = new Fixture();
        var editor = await fixture.OpenAsync();
        var row = editor.Rows[1];
        switch (field)
        {
            case "target": row.Target = input; break;
            case "category": row.Category = input; break;
            case "mode": row.Mode = null; break;
            case "kind": row.Kind = null; break;
            case "age": row.AgeHours = input; break;
            case "depth": row.Depth = input; break;
        }
        editor.Selected = editor.Rows[0];
        await editor.SaveAsync();
        Assert.Same(row, editor.Selected);
        Assert.Contains("Regla 2:", editor.Error);
        Assert.False(Directory.Exists(fixture.Settings));
        Assert.NotNull(editor.AvailableSnapshot);
    }

    [Fact]
    public async Task BoundedPreviewUsesSuppliedMetadataAndProtectionsWithoutReadingTheSample()
    {
        using var fixture = new Fixture();
        var protectedFolder = Path.Combine(fixture.Root, "protected");
        fixture.WriteLegacy([], [protectedFolder]);
        var editor = await fixture.OpenAsync();
        editor.Add();
        var row = editor.Selected!;
        row.Kind = RuleMatchKind.FileNamePattern;
        row.Mode = CleanMode.General;
        row.Target = "vite-*.tmp";
        row.Category = "fixture";
        row.Depth = "1";
        row.AgeHours = "24";
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sample = new RuleSample(CleanMode.General, fixture.Root, Path.Combine(fixture.Root, "VITE-.TMP"),
            false, now.AddHours(-25), now);
        Assert.False(File.Exists(sample.Path));
        Assert.Equal(RulePreview.Match, editor.Preview(sample));
        Assert.Equal(RulePreview.NoMatch, editor.Preview(sample with { LastWriteUtc = now.AddHours(-24) }));
        Assert.Equal(RulePreview.NoMatch, editor.Preview(sample with { Path = Path.Combine(fixture.Root, "sub", "vite-test.tmp") }));
        Assert.Equal(RulePreview.Protected, editor.Preview(sample with { Path = Path.Combine(protectedFolder, "vite-test.tmp") }));
        Assert.Equal(RulePreview.InvalidSample, editor.Preview(sample with { Path = Path.Combine(fixture.Root, new string('a', 1_025)) }));
        row.Enabled = false;
        Assert.Equal(RulePreview.NoMatch, editor.Preview(sample));
        Assert.False(File.Exists(sample.Path));
        Assert.False(File.Exists(fixture.Sidecar));
    }

    [Fact]
    public async Task EnabledDirectoryRootUnderPersonalProtectionCannotBeSaved()
    {
        using var fixture = new Fixture();
        var root = Path.Combine(fixture.Root, "Private");
        fixture.WriteLegacy([], [root]);
        var editor = await fixture.OpenAsync();
        editor.Add();
        var row = editor.Selected!;
        row.Category = "example";
        row.Target = Path.Combine(root, "sub");
        await editor.SaveAsync();
        Assert.Contains("ruta está protegida", editor.Error);
        Assert.False(File.Exists(fixture.Sidecar));
        row.Enabled = false;
        await editor.SaveAsync();
        Assert.False(fixture.Read().Catalog.Rules[^1].Enabled);
    }

    [Fact]
    public async Task RestoringUnchangedPersistedFactoryRulesDoesNotWriteOrNotify()
    {
        using var fixture = new Fixture();
        var initial = fixture.Read();
        Assert.NotNull(fixture.Store.Save(initial, initial.Catalog).Snapshot);
        var editor = await fixture.OpenAsync();
        var changes = Observe(editor);
        var previous = editor.AvailableSnapshot;
        editor.RestoreFactory();
        await editor.SaveAsync();
        Assert.Same(previous, editor.AvailableSnapshot);
        Assert.True(previous!.IsSameRevision(fixture.Read()));
        Assert.Empty(changes);
    }

    [Fact]
    public async Task SaveErrorPreservesDraftAndLastValidSnapshotAndNeverEmitsSaved()
    {
        using var fixture = new Fixture();
        var first = fixture.Read();
        Assert.NotNull(fixture.Store.Save(first, first.Catalog).Snapshot);
        var before = File.ReadAllBytes(fixture.Sidecar);
        var editor = await fixture.OpenAsync();
        var previous = editor.LastValidSnapshot;
        var row = editor.Rows[0];
        row.Target = "temp-local";
        var changes = Observe(editor);
        using (File.Open(fixture.Sidecar, FileMode.Open, FileAccess.Read, FileShare.None))
            await editor.SaveAsync();

        Assert.Same(previous, editor.LastValidSnapshot);
        Assert.Null(editor.AvailableSnapshot);
        Assert.Same(row, editor.Rows[0]);
        Assert.Equal("temp-local", row.Target);
        Assert.NotEmpty(editor.Error);
        Assert.Equal(before, File.ReadAllBytes(fixture.Sidecar));
        Assert.Equal(new[] { RuleEditorChange.Checking, RuleEditorChange.Failed }, changes.Select(change => change.Kind));
        Assert.Equal(CatalogStatus.Unavailable, changes[1].Status);
    }

    [Fact]
    public async Task ConflictCannotRetryAndExplicitRefreshCarriesThePreviouslyObservedFloor()
    {
        using var fixture = new Fixture();
        var protection = Path.Combine(fixture.Root, "Private");
        fixture.WriteLegacy([], [protection]);
        var editor = await fixture.OpenAsync();
        var prior = editor.LastValidSnapshot!;
        editor.Rows[0].Target = "my-draft";
        var changes = Observe(editor);
        var external = fixture.Store.Save(prior, prior.Catalog.WithRules([])).Snapshot!;
        await editor.SaveAsync();
        Assert.Same(prior, editor.LastValidSnapshot);
        Assert.Equal("my-draft", editor.Rows[0].Target);
        Assert.False(editor.CanSave);
        Assert.Equal(CatalogStatus.Conflict, changes[^1].Status);
        await editor.SaveAsync();
        Assert.Equal(2, changes.Count);
        Assert.True(external.IsSameRevision(fixture.Read()));
        await editor.RefreshAsync();
        Assert.Empty(editor.Rows);
        Assert.True(editor.CanSave);
        Assert.True(external.IsSameRevision(editor.AvailableSnapshot));
        Assert.Equal(protection, Assert.Single(editor.AvailableSnapshot!.Catalog.ManualProtections.ProtectedPaths));

        editor.Add();
        File.Delete(fixture.Sidecar);
        File.Delete(Path.Combine(fixture.Settings, "settings.json"));
        var lastValid = editor.LastValidSnapshot;
        await editor.RefreshAsync();
        Assert.Equal(CatalogStatus.Conflict, changes[^1].Status);
        Assert.Null(editor.AvailableSnapshot);
        Assert.Same(lastValid, editor.LastValidSnapshot);
        Assert.Single(editor.Rows);
    }

    [Fact]
    public async Task UnsupportedBootstrapIsReportedWithoutDefaultsOrStorageWrites()
    {
        var calls = 0;
        var editor = new RuleEditorModel(() =>
        {
            calls++;
            return new DetectionCatalogStore(@"\\unsupported\share");
        });
        var changes = Observe(editor);
        Assert.Equal(0, calls);
        await editor.RefreshAsync();
        Assert.Equal(1, calls);
        Assert.Empty(editor.Rows);
        Assert.Null(editor.LastValidSnapshot);
        Assert.False(editor.CanSave);
        Assert.Contains("no está disponible", editor.Error);
        Assert.Equal(CatalogStatus.Unavailable, changes[^1].Status);
    }

    [Fact]
    public async Task InvalidPresentPreferencesAreNotTreatedAsFirstUse()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Settings);
        File.WriteAllText(fixture.Sidecar, "{");
        var editor = new RuleEditorModel(() => fixture.Store);
        var changes = Observe(editor);
        await editor.RefreshAsync();
        Assert.Null(editor.AvailableSnapshot);
        Assert.Empty(editor.Rows);
        Assert.Contains("datos no válidos", editor.Error);
        Assert.Equal(CatalogStatus.InvalidData, changes[^1].Status);
        Assert.Equal("{", File.ReadAllText(fixture.Sidecar));
    }

    [Fact]
    public async Task LoadingPreviewNoOpAndRealSaveDoNotTouchSyntheticSearchData()
    {
        using var fixture = new Fixture();
        var target = Path.Combine(fixture.Root, "tree-that-must-not-be-walked");
        Directory.CreateDirectory(target);
        var item = Path.Combine(target, "untouched.tmp");
        File.WriteAllBytes(item, [1, 5, 9]);
        var writeTime = File.GetLastWriteTimeUtc(item);
        using var held = File.Open(item, FileMode.Open, FileAccess.Read, FileShare.None);
        var editor = await fixture.OpenAsync();
        Assert.False(Directory.Exists(fixture.Settings));
        var initial = editor.LastValidSnapshot;
        var changes = Observe(editor);
        await editor.SaveAsync();
        Assert.Empty(changes);
        Assert.Same(initial, editor.AvailableSnapshot);
        Assert.False(Directory.Exists(fixture.Settings));
        editor.Add();
        var row = editor.Selected!;
        row.Kind = RuleMatchKind.DirectoryRoot;
        row.Mode = CleanMode.General;
        row.Category = "fixture";
        row.Target = target;
        Assert.Equal(RulePreview.Match, editor.Preview(new(CleanMode.General, target, item, false, null, default)));
        await editor.SaveAsync();
        Assert.True(File.Exists(fixture.Sidecar));
        Assert.Equal(RuleEditorChange.Saved, changes[^1].Kind);
        Assert.Equal(new[] { item }, Directory.GetFileSystemEntries(target));
        held.Dispose();
        Assert.Equal(new byte[] { 1, 5, 9 }, File.ReadAllBytes(item));
        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(item));
    }

    private static List<RuleEditorPreferencesEventArgs> Observe(RuleEditorModel editor)
    {
        List<RuleEditorPreferencesEventArgs> changes = [];
        editor.PreferencesChanged += (_, args) => changes.Add(args);
        return changes;
    }

    internal sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
                ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(parent),
                StringComparer.OrdinalIgnoreCase);
            Root = Path.Combine(parent, $"rule-editor-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }
        public string Settings => Path.Combine(Root, "settings");
        public string Sidecar => Path.Combine(Settings, "detection-catalog.json");
        public DetectionCatalogStore Store => new(Settings);
        public CatalogSnapshot Read() => Assert.IsType<CatalogSnapshot>(Store.Open().Snapshot);
        public async Task<RuleEditorModel> OpenAsync()
        {
            var editor = new RuleEditorModel(() => Store);
            await editor.RefreshAsync();
            Assert.NotNull(editor.AvailableSnapshot);
            return editor;
        }

        public void WriteLegacy(string[] disabled, string[] paths)
        {
            Directory.CreateDirectory(Settings);
            File.WriteAllText(Path.Combine(Settings, "settings.json"),
                JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = disabled, protectedPaths = paths }));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}

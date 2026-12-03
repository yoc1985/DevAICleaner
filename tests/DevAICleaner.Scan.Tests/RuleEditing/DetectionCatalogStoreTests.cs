using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Scan.Tests.RuleEditing;

public sealed class DetectionCatalogStoreTests : Fixture
{
    private string SettingsDirectory => Path.Combine(Root, "settings");
    private string LegacyPath => Path.Combine(SettingsDirectory, "settings.json");
    private string CatalogPath => Path.Combine(SettingsDirectory, "detection-catalog.json");
    private DetectionCatalogStore Store() => new(SettingsDirectory);

    [Fact]
    public void MissingSettingsOpenWithFactoryAndDoNotCreateAnything()
    {
        var snapshot = Ready(Store().Open());
        Assert.Equal(CatalogSource.FactoryDefaults, snapshot.Source);
        Assert.Equal(2, snapshot.Catalog.Rules.Length);
        Assert.Empty(snapshot.Catalog.LegacyRestrictions.ProtectedPaths);
        Assert.False(Directory.Exists(SettingsDirectory));
    }

    [Fact]
    public void V1WithBomMigratesOnSaveOnlyAndCarriesLegacyRestrictionsEvenIfV1LaterGoesMissing()
    {
        var protection = Path.Combine(Root, "Private");
        WriteLegacy(["dotnet_obj", "user_temp_files"], [protection + "\\"], bom: true);
        var legacyBytes = File.ReadAllBytes(LegacyPath);
        var store = Store();
        var migrated = Ready(store.Open());
        Assert.Equal(CatalogSource.LegacyV1, migrated.Source);
        Assert.Equal(2, migrated.Catalog.Rules.Length);
        Assert.All(migrated.Catalog.Rules, rule => Assert.False(rule.Enabled));
        Assert.Empty(migrated.Catalog.ForMode(CleanMode.AiDev));
        Assert.Equal(protection, Assert.Single(migrated.Catalog.LegacyRestrictions.ProtectedPaths), ignoreCase: true);
        Assert.Equal(new[] { LegacyPath }, Directory.GetFiles(SettingsDirectory));
        Assert.Equal(legacyBytes, File.ReadAllBytes(LegacyPath));

        var saved = Ready(store.Save(migrated, migrated.Catalog));
        Assert.Equal(CatalogSource.Version2, saved.Source);
        Assert.Equal(2, saved.Catalog.SchemaVersion);
        Assert.Equal(legacyBytes, File.ReadAllBytes(LegacyPath));
        File.Delete(LegacyPath); // Disposable v1 fixture only.
        var reopened = Ready(Store().Open()).Catalog;
        Assert.All(reopened.Rules, rule => Assert.False(rule.Enabled));
        Assert.Equal(new[] { "dotnet_obj", "user_temp_files" }, reopened.LegacyRestrictions.DisabledRuleIds);
        Assert.Equal(protection, Assert.Single(reopened.LegacyRestrictions.ProtectedPaths), ignoreCase: true);
    }

    [Fact]
    public void RestoreReplacesRulesButKeepsBothSetsOfPersonalProtectionsAndMcpRestrictions()
    {
        var legacy = Path.Combine(Root, "Legacy");
        var additional = Path.Combine(Root, "Additional");
        WriteLegacy(["user_temp_files"], [legacy]);
        var store = Store();
        var first = Ready(store.Open());
        var custom = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "fixture", "*.log", 3, 5));
        var edited = first.Catalog.WithRules([custom]).WithAdditionalProtectedPaths([additional]);
        var saved = Ready(store.Save(first, edited));
        var restored = Ready(store.Save(saved, saved.Catalog.RestoreFactory())).Catalog;

        Assert.Equal(2, restored.Rules.Length);
        Assert.All(restored.Rules, rule => Assert.True(rule.Enabled));
        Assert.Same(ScanCatalog.Factory.General, Assert.Single(restored.ForMode(CleanMode.General)).FactoryRuleForVerification);
        Assert.Equal("user_temp_files", Assert.Single(restored.LegacyRestrictions.DisabledRuleIds));
        Assert.Contains(legacy, restored.LegacyRestrictions.ProtectedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(additional, restored.LegacyRestrictions.ProtectedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(additional, Assert.Single(Ready(Store().Open()).Catalog.AdditionalProtectedPaths), ignoreCase: true);
        Assert.Contains(legacy, restored.WithAdditionalProtectedPaths([]).LegacyRestrictions.ProtectedPaths,
            StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void RoundTripPersistsEditsRemovalDisableAndCustomProvenance()
    {
        var store = Store();
        var first = Ready(store.Open());
        var development = Assert.Single(first.Catalog.ForMode(CleanMode.AiDev));
        var edited = development.Edit(development.Definition with { Target = "out", MaxDepth = 5 });
        var duplicate = edited.Duplicate().WithEnabled(false);
        Ready(store.Save(first, first.Catalog.WithRules([edited, duplicate])));

        var reopened = Ready(Store().Open()).Catalog;
        Assert.Empty(reopened.ForMode(CleanMode.General));
        Assert.Equal(new[] { edited.Id, duplicate.Id }, reopened.Rules.Select(rule => rule.Id));
        Assert.Equal(edited.Definition, Assert.Single(reopened.ForMode(CleanMode.AiDev)).Definition);
        Assert.False(reopened.Rules[1].Enabled);
        Assert.All(reopened.Rules, rule => Assert.Null(rule.FactoryRuleForVerification));
    }

    [Theory]
    [InlineData("{", CatalogStatus.InvalidData)]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""", CatalogStatus.UnsupportedVersion)]
    [InlineData("""{"schemaVersion":2,"schemaVersion":2}""", CatalogStatus.InvalidData)]
    [InlineData("""{"schemaVersion":2,"rules":[]}""", CatalogStatus.InvalidData)]
    [InlineData("""{"schemaVersion":2,"\uD800":null}""", CatalogStatus.InvalidData)]
    public void InvalidPresentCatalogNeverFallsBackToV1OrOverwritesBadInput(string bad, CatalogStatus status)
    {
        WriteLegacy(["user_temp_files"], []);
        var store = Store();
        var expected = Ready(store.Open());
        var valid = Ready(store.Save(expected, expected.Catalog));
        Write(CatalogPath, bad);

        Unusable(store.Open(), status);
        Unusable(store.Save(valid, valid.Catalog.RestoreFactory()), status);
        Assert.Equal(bad, File.ReadAllText(CatalogPath));
        Assert.Empty(valid.Catalog.ForMode(CleanMode.General));
    }

    [Fact]
    public void InvalidLegacyStillBlocksValidV2()
    {
        WriteLegacy([], []);
        var store = Store();
        var first = Ready(store.Open());
        Ready(store.Save(first, first.Catalog));
        var validBytes = File.ReadAllBytes(CatalogPath);
        Write(LegacyPath, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[null]}""");
        Unusable(store.Open(), CatalogStatus.InvalidData);
        Unusable(store.Save(first, first.Catalog), CatalogStatus.InvalidData);
        Assert.Equal(validBytes, File.ReadAllBytes(CatalogPath));
    }

    [Fact]
    public void OversizeCatalogFailsClosedAndDoesNotReplaceLastSnapshotOrBytes()
    {
        var store = Store();
        var first = Ready(store.Open());
        var valid = Ready(store.Save(first, first.Catalog));
        var large = new string(' ', DetectionCatalogStore.MaxCatalogBytes + 1);
        Write(CatalogPath, large);
        Unusable(store.Open(), CatalogStatus.InvalidData);
        Unusable(store.Save(valid, valid.Catalog.WithRules([])), CatalogStatus.InvalidData);
        Assert.Equal(large, File.ReadAllText(CatalogPath));
        Assert.Equal(2, valid.Catalog.Rules.Length);
    }

    [Fact]
    public void UnreadableCatalogAndBlockedReplaceFailWithoutPublishingChanges()
    {
        var store = Store();
        var first = Ready(store.Open());
        var valid = Ready(store.Save(first, first.Catalog));
        var bytes = File.ReadAllBytes(CatalogPath);
        var draft = valid.Catalog.WithRules([]);

        using (File.Open(CatalogPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Unusable(store.Open(), CatalogStatus.Unavailable);
        // Reading succeeds, but Windows does not permit replacing the open destination.
        using (File.Open(CatalogPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Ready(store.Open());
            Unusable(store.Save(valid, draft), CatalogStatus.Unavailable);
        }

        Assert.Equal(bytes, File.ReadAllBytes(CatalogPath));
        Assert.Equal(2, Ready(store.Open()).Catalog.Rules.Length);
        Assert.Empty(Directory.GetFiles(SettingsDirectory, "*.tmp"));
    }

    [Fact]
    public void StaleSaveCannotOverwriteAnotherStoreOrNewLegacyProtections()
    {
        var store = Store();
        var stale = Ready(store.Open());
        var other = Store();
        var initial = Ready(other.Open());
        var committed = Ready(other.Save(initial, initial.Catalog.WithRules([])));
        var bytes = File.ReadAllBytes(CatalogPath);
        Unusable(store.Save(stale, stale.Catalog), CatalogStatus.Conflict);
        Assert.Equal(bytes, File.ReadAllBytes(CatalogPath));
        var protection = Path.Combine(Root, "NewLegacy");
        WriteLegacy(["dotnet_obj"], [protection]);
        Unusable(other.Save(committed, committed.Catalog.RestoreFactory()), CatalogStatus.Conflict);
        Assert.Equal(bytes, File.ReadAllBytes(CatalogPath));
        var fresh = Ready(store.Open()).Catalog;
        Assert.Empty(fresh.Rules);
        Assert.Equal(protection, Assert.Single(fresh.LegacyRestrictions.ProtectedPaths), ignoreCase: true);
    }

    [Fact]
    public void RefreshRejectsAValidReplacementThatLosesAnAlreadyObservedLegacyProtection()
    {
        var store = Store();
        var oldProtection = Path.Combine(Root, "Previous");
        WriteLegacy([], [oldProtection]);
        var previous = Ready(store.Open());
        var saved = Ready(store.Save(previous, previous.Catalog));
        Assert.True(saved.IsSameRevision(Ready(store.Open(saved))));
        Assert.False(saved.IsSameRevision(previous));

        File.Delete(LegacyPath); // Disposable v1 fixture only.
        Assert.Contains(oldProtection, Ready(store.Open(saved)).Catalog.LegacyRestrictions.ProtectedPaths);
        var overwritten = JsonNode.Parse(File.ReadAllBytes(CatalogPath))!.AsObject();
        overwritten["legacyProtectedPaths"] = new JsonArray();
        Write(CatalogPath, overwritten.ToJsonString());

        Unusable(store.Open(saved), CatalogStatus.Conflict);
        Assert.Single(saved.Catalog.LegacyRestrictions.ProtectedPaths);
        File.Delete(CatalogPath); // Disposable v2 fixture only.
        Unusable(store.Open(saved), CatalogStatus.Conflict);
    }

    [Fact]
    public void CompetingWriterLockDoesNotChangeTheLastPublishedCatalog()
    {
        var store = Store();
        var first = Ready(store.Open());
        var saved = Ready(store.Save(first, first.Catalog));
        using (File.Open(Path.Combine(SettingsDirectory, "detection-catalog.lock"), FileMode.Open,
            FileAccess.ReadWrite, FileShare.None))
            Unusable(Store().Save(saved, saved.Catalog.WithRules([])), CatalogStatus.Unavailable);
        Assert.True(saved.IsSameRevision(Ready(store.Open(saved))));
    }

    [Fact]
    public void NewLegacyConstraintsDisableAffectedManualRulesAndPersistOnTheNextSave()
    {
        var store = Store();
        var first = Ready(store.Open());
        var protection = Path.Combine(Root, "Personal");
        var typed = DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.DirectoryRoot, "folder", protection, 0, 3));
        Ready(store.Save(first, first.Catalog.WithRules([.. first.Catalog.Rules, typed])));
        WriteLegacy(["dotnet_obj"], [protection]);

        var restricted = Ready(store.Open());
        Assert.Empty(restricted.Catalog.ForMode(CleanMode.AiDev));
        Assert.False(restricted.Catalog.Rules.Single(rule => rule.Id == typed.Id).Enabled);
        Ready(store.Save(restricted, restricted.Catalog));
        File.Delete(LegacyPath); // Disposable v1 fixture only.
        Assert.Empty(Ready(Store().Open()).Catalog.ForMode(CleanMode.AiDev));
    }

    [Fact]
    public void SaveRefusesADraftThatUsesAnEnabledRootToBypassAnInheritedProtection()
    {
        var store = Store();
        var protection = Path.Combine(Root, "Private");
        WriteLegacy([], [protection]);
        var initial = Ready(store.Open());
        var valid = Ready(store.Save(initial, initial.Catalog));
        var bytes = File.ReadAllBytes(CatalogPath);
        var rooted = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryRoot, "folder", protection, 0, 3));
        var foreignDraft = DetectionCatalog.Factory.WithRules([rooted]);

        Unusable(store.Save(valid, foreignDraft), CatalogStatus.InvalidEdit);
        Assert.Equal(bytes, File.ReadAllBytes(CatalogPath));
        Assert.Equal(protection, Assert.Single(Ready(store.Open()).Catalog.ManualProtections.ProtectedPaths), ignoreCase: true);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("forged-factory")]
    [InlineData("numeric-mode")]
    [InlineData("too-many-rules")]
    [InlineData("duplicate-id")]
    [InlineData("invalid-utf8")]
    public void PersistedV2CannotSmugglePolicyOrExceedRuleBounds(string variant)
    {
        var store = Store();
        var initial = Ready(store.Open());
        var custom = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "test", "*.tmp", 2, 4));
        var saved = Ready(store.Save(initial, initial.Catalog.WithRules([custom])));
        var document = JsonNode.Parse(File.ReadAllBytes(CatalogPath))!.AsObject();
        var rules = document["rules"]!.AsArray();
        var rule = rules[0]!.AsObject();
        switch (variant)
        {
            case "unknown": rule["maxAction"] = "Delete"; break;
            case "forged-factory": rule["id"] = "user_temp_files"; break;
            case "numeric-mode": rule["definition"]!["mode"] = 1; break;
            case "too-many-rules":
                for (var i = 0; i < DetectionCatalog.MaxRules; i++)
                {
                    var clone = rule.DeepClone();
                    clone["id"] = Guid.NewGuid().ToString("D");
                    rules.Add(clone);
                }
                break;
            case "duplicate-id": rules.Add(rule.DeepClone()); break;
            case "invalid-utf8": rule["definition"]!["target"] = "*.XYZ"; break;
        }
        var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
        if (variant == "invalid-utf8")
            bytes[Array.IndexOf(bytes, (byte)'X')] = 0xff;
        File.WriteAllBytes(CatalogPath, bytes);
        Unusable(store.Open(), CatalogStatus.InvalidData);
        Unusable(store.Save(saved, saved.Catalog), CatalogStatus.InvalidData);
        Assert.Equal(bytes, File.ReadAllBytes(CatalogPath));
    }

    [Fact]
    public void ReparseSettingsFileIsNotTreatedAsMissingOrWrittenThrough()
    {
        var store = Store();
        var first = Ready(store.Open());
        Directory.CreateDirectory(SettingsDirectory);
        var target = Path.Combine(Root, "target.json");
        Write(target, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        File.CreateSymbolicLink(LegacyPath, target);
        Unusable(store.Open(), CatalogStatus.Unavailable);
        Unusable(store.Save(first, first.Catalog), CatalogStatus.Unavailable);
        Assert.False(File.Exists(CatalogPath));
        Assert.Equal("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""", File.ReadAllText(target));
    }

    private void WriteLegacy(string[] disabled, string[] paths, bool bom = false)
    {
        Directory.CreateDirectory(SettingsDirectory);
        File.WriteAllText(LegacyPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, disabledRuleIds = disabled, protectedPaths = paths
        }), new UTF8Encoding(bom));
    }

    private static CatalogSnapshot Ready(CatalogStoreResult result)
    {
        Assert.Equal(CatalogStatus.Ready, result.Status);
        return Assert.IsType<CatalogSnapshot>(result.Snapshot);
    }

    private static void Unusable(CatalogStoreResult result, CatalogStatus status)
    {
        Assert.Equal(status, result.Status);
        Assert.Null(result.Snapshot);
    }
}

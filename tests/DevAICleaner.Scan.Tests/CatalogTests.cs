using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class CatalogTests : Fixture
{
    [Fact]
    public void EmbeddedFactoryMatchesExpectedContract()
    {
        var catalog = ScanCatalog.Factory;
        Assert.Equal("1.0.0", catalog.Version);
        Assert.Equal("dotnet_obj", catalog.Development.Id);
        Assert.Equal("user_temp_files", catalog.General.Id);
        Assert.Equal(RiskLevel.Low, catalog.Development.Risk);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"disabledRuleIds":[],"protectedPaths":[]}""")]
    [InlineData("""{"schemaVersion":1,"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""")]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[],"enable":["everything"]}""")]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":["arbitrary"],"protectedPaths":[]}""")]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":["D:relative"]}""")]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[null]}""")]
    [InlineData("""{"schemaVersion":1,"protectedPaths":[]}""")]
    [InlineData("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":null}""")]
    public void SettingsAreStrictAndCannotChangeTheFactory(string json) =>
        Assert.Throws<System.Text.Json.JsonException>(() => ScanSettings.Parse(json));

    [Fact]
    public async Task MissingSettingsDefaultButPresentInvalidOrUnreadableRefuse()
    {
        var settings = Path.Combine(Root, "settings.json");
        TempFile("old.tmp");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings), new TestClock(Now));
        Assert.Single((await scanner.ScanAsync(General(Temp))).Items);
        Write(settings, "{");
        var invalid = await scanner.ScanAsync(General(Temp));
        Assert.Equal(ScanStatus.Refused, invalid.Status);
        Assert.Equal(1, invalid.Omissions[SkipReason.SettingsUnavailable]);
        Assert.Single(invalid.Omissions);
        Assert.Equal(0, invalid.EntriesVisited);

        Write(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        using var blocker = File.Open(settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var unreadable = await scanner.ScanAsync(General(Temp));
        Assert.Equal(ScanStatus.Refused, unreadable.Status);
        Assert.Equal(1, unreadable.Omissions[SkipReason.SettingsUnavailable]);
        Assert.Equal(1, unreadable.Omissions.GetValueOrDefault(SkipReason.AccessDenied));
        Assert.Empty(unreadable.Items);
        Assert.Equal(0, unreadable.EntriesVisited);
    }

    [Fact]
    public async Task LoadedExtraProtectionRestrictsButDoesNotRewriteSettings()
    {
        var settings = Path.Combine(Root, "settings.json");
        var protectedFile = TempFile("extra.tmp");
        var visible = TempFile("visible.tmp");
        var json = $$"""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[{{System.Text.Json.JsonSerializer.Serialize(protectedFile)}}]}""";
        Write(settings, json);
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings), new TestClock(Now));
        var result = await scanner.ScanAsync(General(Temp));
        Assert.Equal(visible, Assert.Single(result.Items).FullPath, ignoreCase: true);
        Assert.Equal(1, result.Omissions[SkipReason.ProtectedPath]);
        Assert.Equal(json, File.ReadAllText(settings));
    }

    [Fact]
    public async Task SuppliedDefaultsCannotOverrideStoredDisableOrUnreadableSettings()
    {
        var settings = Path.Combine(Root, "settings.json");
        TempFile("old.tmp");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings), new TestClock(Now));
        var request = new ScanRequest(CleanMode.General, [Temp], ScanSettings.Default);
        Write(settings, """{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
        var disabled = await scanner.ScanAsync(request);
        Assert.Equal(ScanStatus.Refused, disabled.Status);
        Assert.Equal(1, disabled.Omissions[SkipReason.RuleDisabled]);
        Assert.Equal(0, disabled.EntriesVisited);

        using var blocker = File.Open(settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var locked = await scanner.ScanAsync(request);
        Assert.Equal(ScanStatus.Refused, locked.Status);
        Assert.Equal(1, locked.Omissions[SkipReason.SettingsUnavailable]);
        Assert.Equal(1, locked.Omissions.GetValueOrDefault(SkipReason.AccessDenied));
    }

    [Fact]
    public async Task ReparseProtectionReportsSpecificCauseAndNeverToursRoots()
    {
        TempFile("old.tmp");
        var guard = Path.Combine(Root, "protect.fixture");
        var target = Path.Combine(Root, "target.fixture");
        Write(target, "synthetic");
        File.CreateSymbolicLink(guard, target);
        var result = await Scanner(guard).ScanAsync(General(Temp));
        Assert.Equal(ScanStatus.Refused, result.Status);
        Assert.Equal(1, result.Omissions[SkipReason.ProtectionUnavailable]);
        Assert.Equal(1, result.Omissions.GetValueOrDefault(SkipReason.ReparsePoint));
        Assert.Equal(0, result.EntriesVisited);
        Assert.Empty(result.Items);
    }
}

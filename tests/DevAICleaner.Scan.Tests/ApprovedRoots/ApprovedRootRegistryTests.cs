using DevAICleaner.Core;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.ApprovedRoots;

public sealed class ApprovedRootRegistryTests : Fixture
{
    private string Settings => Path.Combine(Root, "DevAICleaner");
    private string RegistryPath => Path.Combine(Settings, "approved-roots.json");
    private string CreateFolder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
    private ApprovedRootRegistry Registry(params string[] protectedPaths) =>
        new(Settings, new ScanProtectionContext(Temp, protectedPaths, Path.Combine(Settings, "settings.json")));

    [Fact]
    public void FirstOpenNeitherCreatesSettingsNorSavesGeneralOnlyTemp()
    {
        var registry = Registry();
        var first = Ready(registry.Open(ScanSettings.Default));
        Assert.False(Directory.Exists(Settings));
        Assert.Empty(first.Rows);
        Assert.Equal(Temp, first.GeneralTemp);
        Assert.Equal(ApprovedRootStatus.Refused, registry.Approve(first, Temp, ScanSettings.Default).Status);
        Assert.True(Directory.Exists(Temp));
        Assert.False(File.Exists(RegistryPath));
    }

    [Fact]
    public void ApprovePersistsOneIdentityAndUseRequiresTheExactRevisionAndRow()
    {
        var registry = Registry();
        var stale = Ready(registry.Open(ScanSettings.Default));
        var folder = CreateFolder("Workspace");
        var written = Ready(registry.Approve(stale, folder, ScanSettings.Default));
        Assert.Equal(ApprovedRootStatus.Conflict, registry.Approve(stale, CreateFolder("Other"), ScanSettings.Default).Status);
        var reopened = Registry();
        var read = Ready(reopened.Open(ScanSettings.Default, written));
        var row = Assert.Single(read.Rows);
        Assert.True(row.IsVerified);
        Assert.Equal(folder, row.Path);
        Assert.Null(reopened.Use(read, Assert.Single(written.Rows), ScanSettings.Default));
        var selection = Assert.IsType<ApprovedRootSelection>(reopened.Use(read, row, ScanSettings.Default));
        Assert.Equal(folder, selection.Path);
        Ready(registry.Approve(read, CreateFolder("Extra"), ScanSettings.Default));
        Assert.Null(reopened.Use(read, row, ScanSettings.Default));
        Assert.True(reopened.Verify(selection, ScanSettings.Default));
    }

    [Fact]
    public void ContentionCannotPublishAndSuccessfulEditReplacesRatherThanRewrites()
    {
        var registry = Registry();
        var first = Save(registry, CreateFolder("Workspace"));
        var original = File.ReadAllBytes(RegistryPath);
        var identity = IdentityOfRegistry();
        var lockPath = Path.Combine(Settings, "approved-roots.lock");
        using (new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            Assert.Equal(ApprovedRootStatus.Unavailable,
                registry.Revoke(first, Assert.Single(first.Rows), ScanSettings.Default).Status);
            Assert.Equal(original, File.ReadAllBytes(RegistryPath));
        }
        Assert.Empty(Ready(registry.Revoke(first, Assert.Single(first.Rows), ScanSettings.Default)).Rows);
        Assert.NotEqual(identity, IdentityOfRegistry());
        Assert.Equal([RegistryPath], Directory.GetFiles(Settings));
    }

    [Theory]
    [InlineData("{\"schemaVersion\":2,\"roots\":[]}", ApprovedRootStatus.UnsupportedVersion)]
    [InlineData("{\"schemaVersion\":1,\"roots\":[],\"roots\":[]}", ApprovedRootStatus.InvalidData)]
    [InlineData("{\"schemaVersion\":1,\"roots\":[],\"other\":0}", ApprovedRootStatus.InvalidData)]
    [InlineData("{\"schemaVersion\":1,\"roots\":null}", ApprovedRootStatus.InvalidData)]
    [InlineData("{\"schemaVersion\":1,\"roots\":[],}", ApprovedRootStatus.InvalidData)]
    [InlineData("{\"schemaVersion\":1", ApprovedRootStatus.InvalidData)]
    [InlineData("{\"schemaVersion\":1,\"\\ud800\":[],\"roots\":[]}", ApprovedRootStatus.InvalidData)]
    public void InvalidRegistryHasNoSnapshotAndCannotBeOverwritten(string json, ApprovedRootStatus status)
    {
        var registry = Registry();
        var empty = Ready(registry.Open(ScanSettings.Default));
        Directory.CreateDirectory(Settings);
        File.WriteAllText(RegistryPath, json);
        var read = registry.Open(ScanSettings.Default);
        Assert.Equal(status, read.Status);
        Assert.Null(read.Snapshot);
        Assert.Equal(status, registry.Approve(empty, CreateFolder("Workspace"), ScanSettings.Default).Status);
        Assert.Equal(json, File.ReadAllText(RegistryPath));
    }

    [Fact]
    public void OversizeAndUnreadableRegistryFailClosed()
    {
        var registry = Registry();
        Directory.CreateDirectory(Settings);
        File.WriteAllBytes(RegistryPath, new byte[512 * 1024 + 1]);
        Assert.Equal(ApprovedRootStatus.InvalidData, registry.Open(ScanSettings.Default).Status);
        using var locked = new FileStream(RegistryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(ApprovedRootStatus.Unavailable, registry.Open(ScanSettings.Default).Status);
    }

    [Fact]
    public void MissingRegistryAfterPreviousReadIsNotAFirstUse()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var saved = Save(registry, folder);
        var row = Assert.Single(saved.Rows);
        var selection = Assert.IsType<ApprovedRootSelection>(registry.Use(saved, row, ScanSettings.Default));
        File.Move(RegistryPath, Path.Combine(Settings, "aside.json"));
        Assert.Equal(ApprovedRootStatus.Conflict, registry.Open(ScanSettings.Default, saved).Status);
        Assert.Equal(ApprovedRootStatus.Conflict, registry.Approve(saved, folder, ScanSettings.Default).Status);
        Assert.False(registry.Verify(selection, ScanSettings.Default));
        Assert.False(File.Exists(RegistryPath));
    }

    [Fact]
    public void ReplacedPathIsNotApprovedButTheEntryRemainsRemovable()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var saved = Save(registry, folder);
        var selection = Assert.IsType<ApprovedRootSelection>(
            registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default));
        Directory.Move(folder, Path.Combine(Root, "Original"));
        Directory.CreateDirectory(folder);
        var read = Ready(registry.Open(ScanSettings.Default, saved));
        var row = Assert.Single(read.Rows);
        Assert.False(row.IsVerified);
        Assert.Null(registry.Use(read, row, ScanSettings.Default));
        Assert.False(registry.Verify(selection, ScanSettings.Default));
        Assert.Empty(Ready(registry.Revoke(read, row, ScanSettings.Default)).Rows);
        Assert.True(Directory.Exists(folder));
        Assert.True(Directory.Exists(Path.Combine(Root, "Original")));
    }

    [Fact]
    public void MissingFolderCanBeRevokedWithoutOpeningIt()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var saved = Save(registry, folder);
        Directory.Move(folder, Path.Combine(Root, "Aside"));
        var read = Ready(registry.Open(ScanSettings.Default, saved));
        var row = Assert.Single(read.Rows);
        Assert.False(row.IsVerified);
        Assert.Empty(Ready(registry.Revoke(read, row, ScanSettings.Default)).Rows);
    }

    [Fact]
    public void RejectsHostileShapesVolumeRootAndUnmappedVolume()
    {
        var registry = Registry();
        var empty = Ready(registry.Open(ScanSettings.Default));
        var folder = CreateFolder("Workspace");
        var unused = Enumerable.Range('D', 23).Select(c => $"{(char)c}:\\")
            .Except(DriveInfo.GetDrives().Select(drive => drive.Name), StringComparer.OrdinalIgnoreCase).First();
        foreach (var path in new[] { folder + "\\", folder.ToLowerInvariant(), folder + "\\..", folder + ":stream",
            folder + "\\PROGRA~1", @"\\?\ " + folder, @"\\host\share", Path.GetPathRoot(folder)!, unused + "Workspace" })
            Assert.Equal(ApprovedRootStatus.Refused, registry.Approve(empty, path, ScanSettings.Default).Status);
        Assert.False(File.Exists(RegistryPath));
    }

    [Fact]
    public void ReparseCandidateAndRegistryDoNotFollowTheirTargets()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var child = Directory.CreateDirectory(Path.Combine(folder, "Child")).FullName;
        var link = Path.Combine(Root, "Link");
        Directory.CreateSymbolicLink(link, folder);
        var empty = Ready(registry.Open(ScanSettings.Default));
        Assert.Equal(ApprovedRootStatus.Refused, registry.Approve(empty, link, ScanSettings.Default).Status);
        Assert.Equal(ApprovedRootStatus.Refused,
            registry.Approve(empty, Path.Combine(link, Path.GetFileName(child)), ScanSettings.Default).Status);
        var target = Path.Combine(folder, "data.json");
        const string data = "{\"schemaVersion\":1,\"roots\":[]}";
        File.WriteAllText(target, data);
        Directory.CreateDirectory(Settings);
        File.CreateSymbolicLink(RegistryPath, target);
        Assert.Equal(ApprovedRootStatus.Unavailable, registry.Open(ScanSettings.Default).Status);
        Assert.Equal(ApprovedRootStatus.Unavailable, registry.Approve(empty, folder, ScanSettings.Default).Status);
        Assert.Equal(data, File.ReadAllText(target));
    }

    [Fact]
    public void ReparseOrReplacedSettingsDirectoryIsNotAnotherRegistry()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var saved = Save(registry, folder);
        var selection = Assert.IsType<ApprovedRootSelection>(
            registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default));
        var moved = Path.Combine(Root, "Moved");
        Directory.Move(Settings, moved);
        Directory.CreateSymbolicLink(Settings, moved);
        Assert.Equal(ApprovedRootStatus.Unavailable, registry.Open(ScanSettings.Default, saved).Status);
        Assert.False(registry.Verify(selection, ScanSettings.Default));
        Directory.Delete(Settings);
        Directory.CreateDirectory(Settings);
        File.Copy(Path.Combine(moved, "approved-roots.json"), RegistryPath);
        Assert.Equal(ApprovedRootStatus.Conflict, registry.Open(ScanSettings.Default, saved).Status);
        Assert.False(registry.Verify(selection, ScanSettings.Default));
    }

    [Fact]
    public void CurrentImmutableAndSessionProtectionsAreApplied()
    {
        var profiles = CreateFolder("Profiles");
        var thirdParty = Directory.CreateDirectory(Path.Combine(profiles, "OtherPerson")).FullName;
        var registry = Registry(profiles);
        var empty = Ready(registry.Open(ScanSettings.Default));
        var protectedName = CreateFolder("secrets");
        var child = Directory.CreateDirectory(Path.Combine(protectedName, "Child")).FullName;
        Directory.CreateDirectory(Path.Combine(Settings, "Subfolder"));
        empty = Ready(registry.Open(ScanSettings.Default));
        foreach (var path in new[] { profiles, thirdParty, protectedName, child, Settings, Path.Combine(Settings, "Subfolder") })
            Assert.Equal(ApprovedRootStatus.Refused, registry.Approve(empty, path, ScanSettings.Default).Status);
        var folder = CreateFolder("Workspace");
        var saved = Ready(registry.Approve(empty, folder, ScanSettings.Default));
        var row = Assert.Single(saved.Rows);
        var restricted = ScanSettings.FromRestrictions([], [Root]);
        Assert.False(Assert.Single(Ready(registry.Open(restricted)).Rows).IsVerified);
        Assert.Null(registry.Use(saved, row, restricted));
    }

    [Fact]
    public void CurrentLegacyAndDetectionCatalogRestrictionsApplyWithoutRegistryEdit()
    {
        var registry = Registry();
        var folder = CreateFolder("Workspace");
        var saved = Save(registry, folder);
        var selection = Assert.IsType<ApprovedRootSelection>(
            registry.Use(saved, Assert.Single(saved.Rows), ScanSettings.Default));
        var store = new DetectionCatalogStore(Settings);
        var initial = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        Assert.NotNull(store.Save(initial, initial.Catalog.WithAdditionalProtectedPaths([folder])).Snapshot);
        Assert.False(registry.Verify(selection, ScanSettings.Default));
        File.Delete(Path.Combine(Settings, "detection-catalog.json"));
        File.WriteAllText(Path.Combine(Settings, "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { folder } }));
        Assert.False(Assert.Single(Ready(registry.Open(ScanSettings.Default)).Rows).IsVerified);
    }

    private FileIdentity IdentityOfRegistry()
    {
        Assert.True(ScanPath.TryParse(RegistryPath, false, out var path));
        using var chain = NodeChain.Open(path, Native.ResolveVolume(path.Drive), () => { });
        return chain.Leaf.Identity;
    }

    private static ApprovedRootSnapshot Save(ApprovedRootRegistry registry, string folder) =>
        Ready(registry.Approve(Ready(registry.Open(ScanSettings.Default)), folder, ScanSettings.Default));

    private static ApprovedRootSnapshot Ready(ApprovedRootResult result)
    {
        Assert.Equal(ApprovedRootStatus.Ready, result.Status);
        return Assert.IsType<ApprovedRootSnapshot>(result.Snapshot);
    }
}

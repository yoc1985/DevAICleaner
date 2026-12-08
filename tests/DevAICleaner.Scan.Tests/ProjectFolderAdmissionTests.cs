using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Theory]
    [InlineData("unchanged")]
    [InlineData("Debug")]
    [InlineData("Release")]
    [InlineData("Both")]
    [InlineData("bin-new-child")]
    [InlineData("unknown-descendant")]
    [InlineData("replacement")]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("unrelated-index-update")]
    [InlineData("unrelated-head-update")]
    [InlineData("settings")]
    public async Task ProjectFolderAdmissionTests_CompareFreshOwnedFolderState(string change)
    {
        var (project, obj) = CreateProject();
        await RestoreOffline(project);
        var target = obj;
        var relative = "obj";
        var binCase = change is "Debug" or "Release" or "Both" or "bin-new-child";
        var configurations = change == "Both" ? new[] { "Debug", "Release" }
            : new[] { change == "Release" ? "Release" : "Debug" };
        if (binCase)
        {
            foreach (var configuration in configurations)
                await BuildLibrary(project, configuration);
            target = Path.Combine(Root, "bin");
            relative = "bin";
        }
        var git = Path.Combine(Root, ".git");
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, name));
        Write(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        var head = Path.Combine(git, "refs", "heads", "main");
        var emptyTree = StoreAdmissionObject(git, "tree", []);
        Write(head, StoreAdmissionCommit(git, emptyTree) + "\n");
        var index = Path.Combine(git, "index");
        byte[] emptyIndex = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        File.WriteAllBytes(index, [.. emptyIndex, .. SHA1.HashData(emptyIndex)]);
        var settings = Path.Combine(Root, "settings.json");
        var scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], settings));
        var plan = await Prepare(scanner, Root);
        var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
        var finding = Assert.Single(findings, folder => folder.FullPath == target);
        if (binCase)
        {
            foreach (var configuration in configurations)
            {
                var child = Assert.Single(findings, folder => folder.FullPath == Path.Combine(target, configuration));
                Assert.Null(await scanner.ObserveProjectFolderAsync(plan, child, default));
            }
        }
        var before = Tree(target);
        var legacy = await scanner.ScanManualAsync(plan);

        var reviewed = Assert.IsType<ProjectFolderSnapshot>(await scanner.ObserveProjectFolderAsync(plan, finding, default));
        Assert.Equal(target, reviewed.Tree.FullPath);
        Assert.Equal(relative, reviewed.Git.RepositoryRelativePath);
        Assert.Equal(before, Tree(target));
        var after = await scanner.ScanManualAsync(plan);
        Assert.Equal((legacy.Status, legacy.EntriesVisited, legacy.EstimatedBytes), (after.Status, after.EntriesVisited, after.EstimatedBytes));
        Assert.Equal(legacy.Omissions.OrderBy(pair => pair.Key), after.Omissions.OrderBy(pair => pair.Key));
        Assert.Equal(legacy.Items.Select(FileResult), after.Items.Select(FileResult));

        switch (change)
        {
            case "bin-new-child":
                Write(Path.Combine(target, "notes.txt"), "Owned notes.");
                break;
            case "unknown-descendant":
                Write(Path.Combine(obj, "notes.txt"), "Owned notes.");
                break;
            case "replacement":
                var previous = obj + "-previous";
                Directory.Move(obj, previous);
                Directory.CreateDirectory(obj);
                foreach (var file in Directory.EnumerateFiles(previous))
                    File.Copy(file, Path.Combine(obj, Path.GetFileName(file)));
                Assert.Equal(before, Tree(obj));
                break;
            case "index":
            case "unrelated-index-update":
                var blob = Convert.FromHexString(StoreAdmissionObject(git, "blob", "Owned notes."u8));
                var name = Encoding.UTF8.GetBytes(change == "index" ? "obj/notes.txt" : "notes.txt");
                var row = new byte[(62 + name.Length + 8) & ~7];
                BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(24), Convert.ToUInt32("100644", 8));
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(60), (ushort)name.Length);
                blob.CopyTo(row, 40);
                name.CopyTo(row, 62);
                emptyIndex[11] = 1;
                byte[] populated = [.. emptyIndex, .. row];
                File.WriteAllBytes(index, [.. populated, .. SHA1.HashData(populated)]);
                break;
            case "head":
            case "unrelated-head-update":
                var notes = Convert.FromHexString(StoreAdmissionObject(git, "blob", "Owned notes."u8));
                var subtree = StoreAdmissionObject(git, "tree", [.. "100644 notes.txt\0"u8, .. notes]);
                var root = change == "head" ? StoreAdmissionObject(git, "tree", [.. "40000 obj\0"u8, .. Convert.FromHexString(subtree)]) : subtree;
                Write(head, StoreAdmissionCommit(git, root) + "\n");
                break;
            case "settings":
                Write(settings, """{"disabledRuleIds":["dotnet_obj"],"protectedPaths":[]}""");
                break;
        }

        var fresh = await scanner.ObserveProjectFolderAsync(plan, finding, default);
        Assert.Equal(change is "unchanged" or "Debug" or "Release" or "Both", reviewed.Matches(fresh));
        if (change is "unrelated-index-update" or "unrelated-head-update")
        {
            Assert.NotNull(fresh);
            Assert.True(reviewed.Tree.Matches(fresh.Tree));
            Assert.NotEqual(reviewed.Git.MetadataDigest, fresh.Git.MetadataDigest);
        }
        Assert.True(File.Exists(project));
        if (change is not ("unknown-descendant" or "bin-new-child"))
            Assert.Equal(before, Tree(target));
        Assert.Null(await scanner.ObserveProjectFolderAsync(plan, finding, new CancellationToken(true)));
        Assert.Null(await Scanner().ObserveProjectFolderAsync(plan, finding, default));
        if (change == "unchanged")
        {
            var other = Directory.CreateDirectory(Path.Combine(Root, "other")).FullName;
            Assert.Null(await scanner.ObserveProjectFolderAsync(await Prepare(scanner, other), finding, default));
        }
    }

    private static object FileResult(CleanItem item) => new { item.FullPath, item.Rule.Id, item.Kind, item.Identity,
        item.EstimatedBytes, item.LastWriteTimeUtc, item.InspectionReason, item.IsDirectory, item.Snapshot };

    private static string StoreAdmissionCommit(string git, string tree) => StoreAdmissionObject(git, "commit",
        Encoding.ASCII.GetBytes($"tree {tree}\nauthor Fixture <fixture@example.invalid> 1 +0000\ncommitter Fixture <fixture@example.invalid> 1 +0000\n\nOwned fixture\n"));

    private static string StoreAdmissionObject(string git, string kind, ReadOnlySpan<byte> payload)
    {
        byte[] raw = [.. Encoding.ASCII.GetBytes($"{kind} {payload.Length}\0"), .. payload];
        var id = Convert.ToHexStringLower(SHA1.HashData(raw));
        var bucket = Directory.CreateDirectory(Path.Combine(git, "objects", id[..2])).FullName;
        using var output = File.Create(Path.Combine(bucket, id[2..]));
        using var compressed = new ZLibStream(output, CompressionLevel.Optimal);
        compressed.Write(raw);
        return id;
    }
}

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

[CollectionDefinition(nameof(ProjectFolderGitEvidenceTests), DisableParallelization = true)]
public sealed class ProjectFolderGitEnvironmentCollection;

[Collection(nameof(ProjectFolderGitEvidenceTests))]
public sealed class ProjectFolderGitEvidenceTests : Fixture
{
    internal string FixtureRoot => Root;
    internal string FixtureTemp => Temp;

    [Fact]
    public void DirectoryEvidenceRejectsOrdinaryFilesAndNonAllowlistedChildren()
    {
        Initialize("obj");
        Write(Path.Combine(Root, "novel.data"), "synthetic");
        Assert.NotNull(Probe("obj"));
        Assert.Null(Probe("novel.data"));
        Assert.Null(Probe("obj/other"));
    }

    private const string DefaultConfig = "[core]\n\trepositoryformatversion = 0\n\tfilemode = false\n\tbare = false\n\tlogallrefupdates = true\n\tsymlinks = false\n\tignorecase = true\n";
    internal string? GitRoot { get; set; }
    private string Git => Path.Combine(GitRoot ?? Root, ".git");
    private string MainRef => Path.Combine(Git, "refs", "heads", "main");

    [Fact]
    public void FolderEntryPointRejectsAnOrdinaryDirectFile()
    {
        Initialize("obj");
        Write(Path.Combine(Root, "leaf.data"), "synthetic");
        Assert.Null(Probe("leaf.data"));
        Assert.NotNull(Probe("obj"));
    }

    [Theory]
    [InlineData("obj", "obj-other")]
    [InlineData("bin", "bin-other")]
    [InlineData("bin/Debug", "bin/Debugger")]
    [InlineData("bin/Release", "bin/Release-notes")]
    public void WholeComponentSiblingDoesNotIntersectInIndexOrHead(string candidate, string sibling)
    {
        var oid = Initialize(candidate);
        var entry = new Entry(sibling + "/nested/owned.dat", oid);
        WriteIndex(entry);
        WriteHead(entry);

        var evidence = Assert.IsType<ProjectFolderGitEvidence>(Probe(candidate));
        Assert.Equal(evidence, Probe(candidate));
    }

    [Theory]
    [InlineData("obj", "OBJ/not-on-disk.dat", 0)]
    [InlineData("obj", "oBj/missing/nested.dat", 1)]
    [InlineData("bin/Debug", "BIN/deBug/not-on-disk.dat", 2)]
    [InlineData("bin/Release", "bin/release", 3)]
    [InlineData("bin/Release", "bin", 0)]
    [InlineData("bin", "bin/Debug/absent.dat", 0)]
    [InlineData("bin", "bin/Release/absent.dat", 1)]
    [InlineData("bin", "BIN/other/absent.dat", 2)]
    [InlineData("bin", "bin/absent.dat", 3)]
    public void AnyIndexStageOrAncestorLeafBlocksTheCandidate(string candidate, string path, int stage)
    {
        var oid = Initialize(candidate);
        Assert.NotNull(Probe(candidate));
        WriteIndex(new Entry(path, oid, Stage: stage));
        Assert.Null(Probe(candidate));
    }

    [Theory]
    [InlineData("obj", "oBJ/deeper/not-on-disk.txt")]
    [InlineData("bin/Debug", "bin/DEBUG")]
    [InlineData("bin/Release", "bin")]
    [InlineData("bin", "BIN/other/absent.dat")]
    [InlineData("bin", "bin")]
    public void HeadAloneBlocksTrackedPathsMissingFromDisk(string candidate, string path)
    {
        var oid = Initialize(candidate);
        Assert.NotNull(Probe(candidate));
        var tree = WriteHead(new Entry(path, oid));
        Assert.False(File.Exists(Path.Combine(Root, path)));
        Assert.Null(Probe(candidate));
        Write(MainRef, tree + "\n"); // A tree object is not a resolved HEAD commit.
        Assert.Null(Probe(candidate));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("head")]
    [InlineData("nested")]
    public void AncestorRepositoryUsesTheActualProjectPrefixAndRefusesGitlinks(string variant)
    {
        var oid = Initialize("nested/Project/obj");
        var project = Path.Combine(Root, "nested", "Project");
        WriteIndex(new Entry("obj/not-the-selected-project.txt", oid));
        Assert.NotNull(Probe("obj", project));
        if (variant == "nested")
            Directory.CreateDirectory(Path.Combine(project, ".git"));
        else if (variant == "index")
            WriteIndex(new Entry("nested", oid, "160000", 2));
        else
            WriteHead(new Entry("nested/Project", oid, "160000"));
        Assert.Null(Probe("obj", project));
    }

    [Theory]
    [InlineData("bin/.git")]
    [InlineData("bin/Debug/.GIT")]
    [InlineData("bin/Debug/deep/.git")]
    public void VisibleNestedGitfilesAreRefused(string marker)
    {
        Initialize("bin/Debug");
        Assert.NotNull(Probe("bin/Debug"));
        Write(Path.Combine(Root, marker), "gitdir: ../elsewhere\n");
        Assert.Null(Probe("bin/Debug"));
    }

    [Theory]
    [InlineData("obj")] // HEAD crosses a disk alias at the first differing component.
    [InlineData("bin/Debug")] // The index crosses a disk alias one component further down.
    public void AmbiguousAlternateSpellingCannotBypassComponentMatching(string candidate)
    {
        var oid = Initialize(candidate);
        var parent = Path.GetDirectoryName(Path.Combine(Root, candidate))!;
        var target = Path.Combine(Root, candidate);
        var trackedPath = candidate == "obj" ? "ALT/absent.dat" : "bin/ALT/absent.dat";
        if (candidate == "obj")
            WriteHead(new Entry(trackedPath, oid));
        else
            WriteIndex(new Entry(trackedPath, oid));
        Assert.NotNull(Probe(candidate));
        Directory.CreateSymbolicLink(Path.Combine(parent, "ALT"), target);
        Assert.Null(Probe(candidate));
    }

    [Fact]
    public void ConventionalWorktreeDoesNotMaskANestedBareRepositoryLayout()
    {
        Initialize("obj");
        Assert.NotNull(Probe("obj"));
        var nested = Path.Combine(Root, "obj", "vendor.git");
        Write(Path.Combine(nested, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(nested, "objects"));
        Directory.CreateDirectory(Path.Combine(nested, "refs"));
        Assert.Null(Probe("obj"));
    }

    [Fact]
    public void ProcessGitOverrideAndCancellationAreNotAccepted()
    {
        Initialize("obj");
        Assert.NotNull(Probe("obj"));
        const string key = "GIT_INDEX_FILE";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, Path.Combine(Root, "alternate-index"));
            Assert.Null(Probe("obj"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => Probe("obj", checkpoint: cancellation.Token.ThrowIfCancellationRequested));
        Assert.NotNull(Probe("obj"));
    }

    [Theory]
    [InlineData("gitdir-alias")]
    [InlineData("ref-alias")]
    [InlineData("worktree")]
    [InlineData("include")]
    [InlineData("fsmonitor")]
    [InlineData("commondir")]
    [InlineData("worktrees")]
    [InlineData("config.worktree")]
    [InlineData("reftable")]
    [InlineData("packed-refs")]
    [InlineData("objects/info/alternates")]
    [InlineData("objects/pack/pack-example.pack")]
    [InlineData("refs/replace")]
    [InlineData("index.lock")]
    public void ObservableAlternatesAndUnsupportedConfigurationNeverBecomeNonmembership(string variant)
    {
        Initialize("obj");
        Assert.NotNull(Probe("obj"));
        switch (variant)
        {
            case "gitdir-alias":
                var otherGit = Path.Combine(Root, "other-git");
                Directory.Move(Git, otherGit);
                Directory.CreateSymbolicLink(Git, otherGit);
                break;
            case "ref-alias":
                File.Move(MainRef, MainRef + "-elsewhere");
                File.CreateSymbolicLink(MainRef, MainRef + "-elsewhere");
                break;
            case "worktree":
            case "fsmonitor":
                File.AppendAllText(Path.Combine(Git, "config"), $"\t{variant} = ../elsewhere\n");
                break;
            case "include":
                File.AppendAllText(Path.Combine(Git, "config"), "[include]\n\tpath = ../elsewhere\n");
                break;
            default:
                Write(Path.Combine(Git, variant), "unsupported\n");
                break;
        }
        Assert.Null(Probe("obj"));
    }

    [Theory]
    [InlineData("unborn")]
    [InlineData("bad-head")]
    [InlineData("wrong-sha")]
    [InlineData("invalid-zlib")]
    [InlineData("truncated-zlib")]
    [InlineData("trailing-zlib")]
    [InlineData("tree-collision")]
    [InlineData("index-collision")]
    [InlineData("index-stage-collision")]
    [InlineData("index-checksum")]
    [InlineData("index-v4")]
    [InlineData("split-index")]
    [InlineData("unknown-index-extension")]
    [InlineData("object-budget")]
    public void UnresolvedOrMalformedInputCannotBeTakenForAnEmptyRepository(string variant)
    {
        var oid = Initialize("obj");
        Assert.NotNull(Probe("obj"));
        var commit = File.ReadAllText(MainRef).TrimEnd();
        var path = ObjectPath(commit);
        switch (variant)
        {
            case "unborn": File.Move(MainRef, MainRef + "-outside"); break;
            case "bad-head": Write(Path.Combine(Git, "HEAD"), "ref: refs/heads/../elsewhere\n"); break;
            case "wrong-sha": File.Copy(ObjectPath(oid), path, true); break;
            case "invalid-zlib": Write(path, "not zlib"); break;
            case "truncated-zlib": File.WriteAllBytes(path, File.ReadAllBytes(path)[..^1]); break;
            case "trailing-zlib": File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0]); break;
            case "tree-collision": WriteHead(new("Safe/a", oid), new("safe/b", oid)); break;
            case "index-collision": WriteIndex(new("Safe/a", oid), new("safe/b", oid)); break;
            case "index-stage-collision": WriteIndex(new("safe/a", oid), new("safe/a", oid, Stage: 2)); break;
            case "index-checksum": Write(Path.Combine(Git, "index"), "not an index"); break;
            case "index-v4": RewriteIndex(data => { data[7] = 4; return data; }); break;
            case "split-index": RewriteIndex(data => [.. data, .. "link\0\0\0\0"u8]); break;
            case "unknown-index-extension": RewriteIndex(data => [.. data, .. "TEST\0\0\0\0"u8]); break;
            case "object-budget":
                using (var zlib = new ZLibStream(File.Create(path), CompressionLevel.Optimal))
                    zlib.Write(new byte[512 * 1024 + 1]);
                break;
        }
        Assert.Null(Probe("obj"));
    }

    [Fact]
    public void ChangedEvidenceIsDifferentEvenWhenNothingIntersectsTheFolder()
    {
        var oid = Initialize("obj");
        var first = Assert.IsType<ProjectFolderGitEvidence>(Probe("obj"));
        WriteIndex(new Entry("safe/index.txt", oid));
        var second = Assert.IsType<ProjectFolderGitEvidence>(Probe("obj"));
        Assert.NotEqual(first, second);
        WriteHead(new Entry("safe/head.txt", oid));
        var third = Assert.IsType<ProjectFolderGitEvidence>(Probe("obj"));
        Assert.NotEqual(second, third);
        Write(Path.Combine(Git, "HEAD"), File.ReadAllText(MainRef));
        Assert.NotEqual(third, Assert.IsType<ProjectFolderGitEvidence>(Probe("obj")));
        Assert.Null(Probe("OBJ"));
        Assert.Null(Probe("bin"));
        Assert.Null(Probe("obj/nested"));
    }

    private ProjectFolderGitEvidence? Probe(string relative, string? projectPath = null, Action? checkpoint = null)
    {
        Assert.True(ScanPath.TryParse(projectPath ?? Root, false, out var path));
        using var chain = NodeChain.Open(path, Native.ResolveVolume(path.Drive), static () => { });
        return ProjectFolderGitEvidence.Probe(chain.Leaf, relative, checkpoint ?? (() => { }));
    }

    internal string Initialize(string candidate)
    {
        Directory.CreateDirectory(Path.Combine(Root, candidate));
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(Git, name));
        Write(Path.Combine(Git, "config"), DefaultConfig);
        Write(Path.Combine(Git, "HEAD"), "ref: refs/heads/main\n");
        var oid = StoreObject("blob", "synthetic content\n"u8);
        WriteIndex(new Entry("Source.cs", oid));
        WriteHead(new Entry("Source.cs", oid));
        return oid;
    }

    internal string WriteHead(params Entry[] entries)
    {
        var tree = Tree(entries);
        var commit = StoreObject("commit", Encoding.ASCII.GetBytes(
            $"tree {tree}\nauthor Fixture <fixture@example.invalid> 1 +0000\ncommitter Fixture <fixture@example.invalid> 1 +0000\n\nSynthetic fixture\n"));
        Write(MainRef, commit + "\n");
        return tree;
    }

    private string Tree(Entry[] entries)
    {
        using var buffer = new MemoryStream();
        var nodes = entries.GroupBy(entry => entry.Name.Split('/')[0], StringComparer.Ordinal)
            .Select(group => (group.Key, Branch: group.First().Name.Contains('/'), Entries: group.ToArray()))
            .OrderBy(node => node.Key + (node.Branch ? "/" : ""), StringComparer.Ordinal);
        foreach (var (name, branch, descendants) in nodes)
        {
            var mode = branch ? "40000" : descendants.Single().Mode;
            var oid = branch ? Tree(descendants.Select(entry => entry with { Name = entry.Name[(name.Length + 1)..] }).ToArray())
                : descendants.Single().Oid;
            buffer.Write(Encoding.ASCII.GetBytes($"{mode} {name}\0"));
            buffer.Write(Convert.FromHexString(oid));
        }
        return StoreObject("tree", buffer.ToArray());
    }

    private string StoreObject(string kind, ReadOnlySpan<byte> payload)
    {
        byte[] raw = [.. Encoding.ASCII.GetBytes($"{kind} {payload.Length}\0"), .. payload];
        var id = Convert.ToHexStringLower(SHA1.HashData(raw));
        var path = ObjectPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var destination = File.Create(path);
        using var compression = new ZLibStream(destination, CompressionLevel.Optimal);
        compression.Write(raw);
        return id;
    }

    private string ObjectPath(string id) => Path.Combine(Git, "objects", id[..2], id[2..]);

    internal void WriteIndex(params Entry[] entries)
    {
        using var buffer = new MemoryStream();
        var header = new byte[12];
        "DIRC"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)entries.Length);
        buffer.Write(header);
        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).ThenBy(entry => entry.Stage))
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var row = new byte[(62 + name.Length + 8) & ~7];
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(24), Convert.ToUInt32(entry.Mode, 8));
            Convert.FromHexString(entry.Oid).CopyTo(row, 40);
            BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(60), (ushort)(name.Length | entry.Stage << 12));
            name.CopyTo(row, 62);
            buffer.Write(row);
        }
        WriteIndexBytes(buffer.ToArray());
    }

    private void RewriteIndex(Func<byte[], byte[]> rewrite) =>
        WriteIndexBytes(rewrite(File.ReadAllBytes(Path.Combine(Git, "index"))[..^20]));

    private void WriteIndexBytes(byte[] data) => File.WriteAllBytes(Path.Combine(Git, "index"), [.. data, .. SHA1.HashData(data)]);

    internal sealed record Entry(string Name, string Oid, string Mode = "100644", int Stage = 0);
}

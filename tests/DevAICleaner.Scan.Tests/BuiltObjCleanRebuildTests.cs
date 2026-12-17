namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    [Fact]
    public async Task BuiltObjCleanRebuildTests_RegeneratesExactTreeAtOriginalPathWithoutPriorObj()
    {
        Assert.Equal("NTFS", new DriveInfo(Path.GetPathRoot(Root)!).DriveFormat);
        AssertPlainRebuildAncestry(Root);

        var home = Path.Combine(Root, "project");
        Assert.False(Path.Exists(home));
        var (project, obj) = CreateProject(home);
        Assert.True(ReadPlainRebuildAttributes(home).HasFlag(FileAttributes.Directory), home);
        var git = CreateAdmissionRepository(home);
        var bin = Path.Combine(home, "bin");
        var witness = Path.Combine(home, $".prior-obj-{Guid.NewGuid():N}");
        Assert.False(Path.Exists(obj));
        Assert.False(Path.Exists(bin));
        Assert.False(Path.Exists(witness));

        await RestoreCompilerProfileFixture(project);
        var version = await RunFixtureDotnet(["--version"]);
        Assert.True(version.ExitCode == 0, version.Output + version.Errors);
        Assert.Equal("11.0.100", version.Output.Trim());
        var restored = RebuildTree(obj);
        Assert.Equal(ProducerRestoreFiles, restored.Select(entry => entry.Path));
        Assert.All(restored, entry => Assert.NotNull(entry.Digest));
        AssertPackageFreeGraph(Path.Combine(obj, AssetsName), project, obj);

        string[] configurations = ["Debug", "Release"];
        foreach (var configuration in configurations)
            await BuildLibrary(project, configuration);

        var objBefore = RebuildTree(obj);
        var binBefore = RebuildTree(bin);
        var gitBefore = RebuildTree(git);
        AssertProducerRestoreUnchanged(restored, objBefore);
        foreach (var configuration in configurations)
        {
            var assembly = $@"{configuration}\net10.0\Example.dll";
            Assert.NotNull(Assert.Single(objBefore, entry => entry.Path == assembly).Digest);
            Assert.NotNull(Assert.Single(binBefore, entry => entry.Path == assembly).Digest);
        }
        Assert.All(new[] { ProducerFileList, ProducerAssetsCache }, path =>
            Assert.NotNull(Assert.Single(objBefore, entry => entry.Path == path).Digest));
        var inputs = new[] { project, Path.Combine(home, "Library.cs"), Path.Combine(Root, "global.json"),
            Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, RebuildInput);

        void AssertPreserved()
        {
            AssertRebuildTree("bin", binBefore, RebuildTree(bin));
            AssertRebuildTree(".git", gitBefore, RebuildTree(git));
            AssertRebuildTree("witness", objBefore, RebuildTree(witness));
            Assert.All(inputs, input => Assert.Equal(input.Value, RebuildInput(input.Key)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "empty-source")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "fixture-packages")));
        }

        // The SDK excludes dot-prefixed directories from default items. Keep the witness beside obj,
        // with no imports, project edits, or reads of the paths recorded inside any FileList.
        Assert.False(Path.Exists(witness));
        Directory.Move(obj, witness);
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(home),
            path => string.Equals(Path.GetFileName(path), "obj", StringComparison.OrdinalIgnoreCase));
        AssertPreserved();

        await RestoreOffline(project);
        AssertRebuildTree("obj after offline restore", restored, RebuildTree(obj));
        AssertPackageFreeGraph(Path.Combine(obj, AssetsName), project, obj);
        AssertPreserved();

        foreach (var configuration in configurations)
        {
            // Same invocation as BuildLibrary, without its fixture setup write to Library.cs.
            var replay = await RunFixtureDotnet(["build", project, "--configuration", configuration, "--no-restore",
                "--disable-build-servers", .. NoDirectoryImports]);
            Assert.True(replay.ExitCode == 0, $"Offline build exit {replay.ExitCode}: {replay.Output}{replay.Errors}");
            AssertPreserved();
        }

        AssertRebuildTree("obj", objBefore, RebuildTree(obj));
    }

    private static void AssertPlainRebuildAncestry(string path)
    {
        var ancestors = new Stack<string>();
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            ancestors.Push(directory.FullName);
        foreach (var ancestor in ancestors)
            Assert.True(ReadPlainRebuildAttributes(ancestor).HasFlag(FileAttributes.Directory), ancestor);
    }

    private static (string Digest, DateTime Written) RebuildInput(string path)
    {
        Assert.False(ReadPlainRebuildAttributes(path).HasFlag(FileAttributes.Directory), path);
        return (HashFile(path), File.GetLastWriteTimeUtc(path));
    }

    private static FileAttributes ReadPlainRebuildAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint), $"Unexpected reparse point: {path}");
        return attributes;
    }

    private static (string Path, string? Digest)[] RebuildTree(string root)
    {
        if (!Path.Exists(root))
            return [];

        // Establish that Tree's recursive walk will stay inside this private, unshared fixture.
        Assert.True(ReadPlainRebuildAttributes(root).HasFlag(FileAttributes.Directory), root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
            foreach (var child in Directory.EnumerateFileSystemEntries(folder))
                if (ReadPlainRebuildAttributes(child).HasFlag(FileAttributes.Directory))
                    pending.Push(child);
        return Tree(root);
    }

    private static void AssertRebuildTree(string label, (string Path, string? Digest)[] before,
        (string Path, string? Digest)[] after)
    {
        var expected = before.ToDictionary(entry => entry.Path, entry => entry.Digest ?? "<directory>", StringComparer.Ordinal);
        var current = after.ToDictionary(entry => entry.Path, entry => entry.Digest ?? "<directory>", StringComparer.Ordinal);
        var differences = expected.Keys.Union(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Before: expected.GetValueOrDefault(path, "<missing>"),
                After: current.GetValueOrDefault(path, "<missing>")))
            .Where(entry => entry.Before != entry.After)
            .Select(entry => $@"{label}\{entry.Path}: {entry.Before} -> {entry.After}").ToArray();
        Assert.True(differences.Length == 0, string.Join(Environment.NewLine, differences));
    }
}

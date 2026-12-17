using System.Text;

namespace DevAICleaner.Scan.Tests;

public sealed partial class RestoreProvenanceTests
{
    private const string ProducerFileList = @"Debug\net10.0\Example.csproj.FileListAbsolute.txt";
    private const string ProducerAssetsCache = @"Debug\net10.0\Example.assets.cache";
    private static readonly string[] ProducerRestoreFiles =
    [
        "Example.csproj.nuget.dgspec.json", "Example.csproj.nuget.g.props", "Example.csproj.nuget.g.targets",
        "project.assets.json", "project.nuget.cache"
    ];

    [Fact]
    public async Task MR24BuiltObjProducerBoundary_AcceptsUntouchedSnapshot()
    {
        var produced = await BuildProducerSnapshot();
        var current = Tree(produced.Obj);

        Assert.Empty(ProducerMismatches(produced.ObjEntries, current));
        Assert.Equal(produced.ObjEntries, current);
        AssertProducerControlsUnchanged(produced, current);
    }

    [Fact]
    public Task MR24BuiltObjProducerBoundary_RejectsReorderedFileListAtExactLeaf() =>
        AssertProducerSubstitution(ProducerFileList, SwapProducerFileListRows);

    [Fact]
    public Task MR24BuiltObjProducerBoundary_RejectsSingleByteCacheEditAtExactLeaf() =>
        AssertProducerSubstitution(ProducerAssetsCache, bytes =>
        {
            Assert.NotEmpty(bytes);
            bytes[bytes.Length / 2] ^= 0x01;
            return bytes;
        });

    private async Task AssertProducerSubstitution(string relativePath, Func<byte[], byte[]> substitute)
    {
        var produced = await BuildProducerSnapshot();
        var path = Path.Combine(produced.Obj, relativePath);
        var stamp = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        var length = bytes.Length;
        var replacement = substitute(bytes);
        Assert.Equal(length, replacement.Length);
        File.WriteAllBytes(path, replacement);
        File.SetLastWriteTimeUtc(path, stamp);

        Assert.Equal((long)length, new FileInfo(path).Length);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        var current = Tree(produced.Obj);
        Assert.Equal(produced.ObjEntries.Select(entry => entry.Path), current.Select(entry => entry.Path));
        Assert.Equal(produced.ObjEntries.Where(entry => entry.Path != relativePath),
            current.Where(entry => entry.Path != relativePath));
        Assert.NotEqual(Assert.Single(produced.ObjEntries, entry => entry.Path == relativePath).Digest,
            Assert.Single(current, entry => entry.Path == relativePath).Digest);
        AssertProducerControlsUnchanged(produced, current);
        Assert.Equal([relativePath], ProducerMismatches(produced.ObjEntries, current));
    }

    private async Task<ProducerSnapshot> BuildProducerSnapshot()
    {
        Assert.Equal("NTFS", new DriveInfo(Path.GetPathRoot(Root)!).DriveFormat);
        var home = Path.Combine(Root, "project");
        var (project, obj) = CreateProject(home);
        var git = CreateAdmissionRepository(home);
        var bin = Path.Combine(home, "bin");
        Assert.False(Path.Exists(bin));
        Assert.False(Path.Exists(obj));
        await RestoreCompilerProfileFixture(project);
        var version = await RunFixtureDotnet(["--version"]);
        Assert.True(version.ExitCode == 0, version.Output + version.Errors);
        Assert.Equal("11.0.100", version.Output.Trim());
        var restoreEntries = Tree(obj);
        Assert.Equal(ProducerRestoreFiles, restoreEntries.Select(entry => entry.Path));

        await BuildLibrary(project, "Debug");
        await BuildLibrary(project, "Release");

        // Keep the witness in the harness, not in either output tree. It belongs to this run only.
        var objEntries = Tree(obj);
        var binEntries = Tree(bin);
        AssertProducerRestoreUnchanged(restoreEntries, objEntries);
        Assert.All(new[] { "Debug", "Release" }, configuration =>
        {
            var assembly = $@"{configuration}\net10.0\Example.dll";
            Assert.NotNull(Assert.Single(objEntries, entry => entry.Path == assembly).Digest);
            Assert.NotNull(Assert.Single(binEntries, entry => entry.Path == assembly).Digest);
        });
        Assert.All(new[] { ProducerFileList, ProducerAssetsCache }, path =>
            Assert.NotNull(Assert.Single(objEntries, entry => entry.Path == path).Digest));
        AssertPackageFreeGraph(Path.Combine(obj, "project.assets.json"), project, obj);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "fixture-packages")));

        var inputs = new[] { project, Path.Combine(home, "Library.cs"), Path.Combine(Root, "global.json"),
            Path.Combine(Root, "NuGet.Config") }.ToDictionary(path => path, HashFile);
        return new(obj, objEntries, bin, binEntries, restoreEntries, git, Tree(git), inputs);
    }

    private static void AssertProducerControlsUnchanged(ProducerSnapshot produced,
        (string Path, string? Digest)[] currentObj)
    {
        Assert.Equal(produced.BinEntries, Tree(produced.Bin));
        AssertProducerRestoreUnchanged(produced.RestoreEntries, currentObj);
        Assert.Equal(produced.GitEntries, Tree(produced.Git));
        Assert.All(produced.Inputs, entry => Assert.Equal(entry.Value, HashFile(entry.Key)));
    }

    private static void AssertProducerRestoreUnchanged((string Path, string? Digest)[] expected,
        (string Path, string? Digest)[] objEntries) =>
        Assert.Equal(expected, objEntries.Where(entry => ProducerRestoreFiles.Contains(entry.Path, StringComparer.Ordinal)));

    private static byte[] SwapProducerFileListRows(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Equal(bytes, Encoding.UTF8.GetBytes(text));
        var rows = text.Split(Environment.NewLine);
        // Treat FileList rows as text. Never resolve, enumerate or open the locations they name.
        var first = Array.FindIndex(rows, row => Path.IsPathFullyQualified(row));
        Assert.True(first >= 0, "The producer FileList has no absolute row.");
        var second = Array.FindIndex(rows, first + 1, row => row != rows[first] && Path.IsPathFullyQualified(row));
        Assert.True(second > first, "The producer FileList needs two distinct absolute rows.");
        var originalRows = rows.Order(StringComparer.Ordinal).ToArray();
        (rows[first], rows[second]) = (rows[second], rows[first]);
        Assert.Equal(originalRows, rows.Order(StringComparer.Ordinal));
        return Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, rows));
    }

    private static string[] ProducerMismatches((string Path, string? Digest)[] expected,
        (string Path, string? Digest)[] current) =>
        [.. expected.Except(current).Concat(current.Except(expected))
            .Select(entry => entry.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private sealed record ProducerSnapshot(
        string Obj, (string Path, string? Digest)[] ObjEntries, string Bin, (string Path, string? Digest)[] BinEntries,
        (string Path, string? Digest)[] RestoreEntries, string Git, (string Path, string? Digest)[] GitEntries,
        Dictionary<string, string> Inputs);
}

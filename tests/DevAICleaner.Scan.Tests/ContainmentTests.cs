using System.Diagnostics;
using System.Text;
using DevAICleaner.Core;

namespace DevAICleaner.Scan.Tests;

public sealed class ContainmentTests : Fixture
{
    [Fact]
    public async Task JunctionIsRejectedAsDiscoveredChildAndAsExplicitRootAncestor()
    {
        var outside = Directory.CreateDirectory(Path.Combine(Root, "not-granted")).FullName;
        var unrelated = Path.Combine(outside, "deep", "outside.tmp");
        Write(unrelated, "outside fixture");
        File.SetLastWriteTimeUtc(unrelated, Now.AddDays(-2).UtcDateTime);
        var visible = TempFile("visible.tmp");
        var junction = Path.Combine(Temp, "junction");
        Link("/J", junction, outside);

        var scanner = Scanner();
        var direct = await scanner.ScanAsync(General(Path.Combine(junction, "deep")));
        Assert.Empty(direct.Items);
        Assert.Equal(1, direct.Omissions[SkipReason.ReparsePoint]);
        Assert.Equal(0, direct.EntriesVisited);

        var found = await scanner.ScanAsync(General(Temp));
        Assert.Equal(visible, Assert.Single(found.Items).FullPath);
        Assert.Equal(1, found.Omissions[SkipReason.ReparsePoint]);
        Assert.Equal(2, found.EntriesVisited);
    }

    [Fact]
    public async Task FileAndDirectorySymbolicLinksDoNotExposeTheirTargets()
    {
        var outside = Path.Combine(Root, "not-granted", "outside.tmp");
        Write(outside, "outside fixture");
        File.SetLastWriteTimeUtc(outside, Now.AddDays(-2).UtcDateTime);
        File.CreateSymbolicLink(Path.Combine(Temp, "file-link.tmp"), outside);
        var dirLink = Path.Combine(Temp, "dir-link");
        Directory.CreateSymbolicLink(dirLink, Path.GetDirectoryName(outside)!);
        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Empty(result.Items);
        Assert.Equal(2, result.Omissions[SkipReason.ReparsePoint]);
        Assert.Equal(2, result.EntriesVisited);
        var root = await Scanner().ScanAsync(General(dirLink));
        Assert.Empty(root.Items);
        Assert.Equal(1, root.Omissions[SkipReason.ReparsePoint]);
        Assert.Equal(0, root.EntriesVisited);
    }

    [Fact]
    public async Task HardLinkToAnUngrantedNameIsNotACandidate()
    {
        var outside = Path.Combine(Root, "ungranted.tmp");
        Write(outside, "ungranted fixture");
        File.SetLastWriteTimeUtc(outside, Now.AddDays(-2).UtcDateTime);
        Link("/H", Path.Combine(Temp, "inside.tmp"), outside);
        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.UnsafeFile]);
    }

    [Fact]
    public async Task FileWithAnAlternateDataStreamIsNotACandidate()
    {
        var file = TempFile("streams.tmp");
        File.WriteAllText(file + ":extra", "synthetic unclassified stream");
        File.SetLastWriteTimeUtc(file, Now.AddDays(-2).UtcDateTime);
        var result = await Scanner().ScanAsync(General(Temp));
        Assert.Empty(result.Items);
        Assert.Equal(1, result.Omissions[SkipReason.UnsafeFile]);
    }

    [Fact]
    public async Task ExplicitDescendantCannotBypassHiddenDirectoryExclusion()
    {
        TempFile(@"hidden\descendant\stale.tmp");
        var hidden = Path.Combine(Temp, "hidden");
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        var scanner = Scanner();

        var found = await scanner.ScanAsync(General(Temp));
        Assert.Empty(found.Items);
        Assert.Equal(1, found.Omissions[SkipReason.UnsafeFile]);
        var explicitDescendant = await scanner.ScanAsync(General(Path.Combine(hidden, "descendant")));
        Assert.Empty(explicitDescendant.Items);
        Assert.Equal(1, explicitDescendant.Omissions[SkipReason.UnsafeFile]);
        Assert.Equal(0, explicitDescendant.EntriesVisited);
    }

    private static void Link(string kind, string link, string target)
    {
        // /C invokes mklink, a cmd builtin. Reject cmd metacharacters even in the fixture parent.
        Assert.True(kind is "/J" or "/H");
        Assert.All(new[] { link, target }, path =>
            Assert.All(path, ch => Assert.True(char.IsAsciiLetterOrDigit(ch) || ch is '\\' or ':' or ' ' or '-' or '_' or '.')));

        var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = $"/D /V:OFF /C mklink {kind} \"{link}\" \"{target}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(link)!
        };
        using var child = Process.Start(cmd) ?? throw new InvalidOperationException("Failed to start fixture link command.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(5_000))
        {
            child.Kill(entireProcessTree: true);
            Assert.True(child.WaitForExit(5_000), "The owned link command did not stop.");
            Assert.Fail("The fixture link command timed out.");
        }
        Assert.True(child.ExitCode == 0, $"mklink exit {child.ExitCode}: {output.GetAwaiter().GetResult()} {errors.GetAwaiter().GetResult()}");
    }
}

using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class DesktopDotnetAcceptanceFixtureTests
{
    [Fact]
    public async Task OptInProjectsAdmitOnlyExactRestoreObjAndWholeBin()
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT");
        Assert.True(parent is not null && Path.IsPathFullyQualified(parent)
            && !string.Equals(Path.GetPathRoot(parent), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));
        var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        var dev = Directory.CreateDirectory(Path.Combine(root, "dev with spaces")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        using var manifest = await Generate(dev, temp);
        var fixture = manifest.RootElement;
        var dotnet = fixture.GetProperty("Dotnet");
        Assert.Equal("11.0.100", GetPath(dotnet, "SdkVersion"));
        Assert.Equal(Path.Combine(dev, "dac-dotnet-" + GetPath(fixture, "RunId")), GetPath(dotnet, "Root"));
        var restore = GetPath(dotnet, "RestoreProject");
        var build = GetPath(dotnet, "BuildProject");
        Assert.Equal(Path.Combine(GetPath(dotnet, "Root"), "restore-only"), restore);
        Assert.Equal(Path.Combine(GetPath(dotnet, "Root"), "debug-release"), build);
        Assert.Equal(Path.Combine(restore, "obj"), GetPath(dotnet, "RestoreObj"));
        Assert.Equal(Path.Combine(build, "bin"), GetPath(dotnet, "BuildBin"));
        Assert.Equal(Path.Combine(build, "obj"), GetPath(dotnet, "BuiltObj"));
        Assert.False(Directory.Exists(Path.Combine(restore, "bin")));
        Assert.True(File.Exists(Path.Combine(build, "obj", "Release", "net10.0", "Sample.dll")));
        var draft = GetPath(fixture.GetProperty("Files"), "Draft");
        Assert.Equal(draft, Assert.Single(Directory.EnumerateFileSystemEntries(GetPath(fixture, "DeveloperRoot"))));
        Assert.Equal(9, fixture.GetProperty("Files").EnumerateObject().Count());

        await AssertAdmitted(restore, GetPath(dotnet, "RestoreObj"), DotnetCleanupFolderKind.RestoreObj);
        await AssertAdmitted(build, GetPath(dotnet, "BuildBin"), DotnetCleanupFolderKind.Bin);

        async Task AssertAdmitted(string project, string target, DotnetCleanupFolderKind kind)
        {
            var scanner = new WindowsScanner(new ScanProtectionContext(temp, []));
            var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]));
            var plan = Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
            var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan);
            var finding = Assert.Single(findings, item => item.Kind is DotnetCleanupFolderKind.Bin or DotnetCleanupFolderKind.RestoreObj);
            Assert.Equal(kind, finding.Kind);
            Assert.Equal(target, finding.FullPath);
            var snapshot = Assert.IsType<ProjectFolderSnapshot>(await scanner.ObserveProjectFolderAsync(plan, finding, default));
            Assert.True(finding.Matches(snapshot.Tree));
            Assert.Equal(Path.GetFileName(target), snapshot.Git.RepositoryRelativePath);
            if (kind == DotnetCleanupFolderKind.Bin)
            {
                Assert.DoesNotContain(findings, item => item.FullPath == GetPath(dotnet, "BuiltObj"));
                foreach (var configuration in new[] { "Debug", "Release" })
                {
                    var config = Assert.Single(findings, item => item.FullPath == Path.Combine(target, configuration));
                    Assert.Null(await scanner.ObserveProjectFolderAsync(plan, config, default));
                }
            }
        }
    }

    private static string GetPath(JsonElement element, string property) => element.GetProperty(property).GetString()!;

    private static async Task<JsonDocument> Generate(string dev, string temp, [CallerFilePath] string source = "")
    {
        // The offline runner keeps binaries outside the checkout; locate the script from the source file instead.
        var generator = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "fixtures", "New-DesktopAcceptanceFixture.ps1"));
        Assert.True(File.Exists(generator), $"Generator not found: {generator}");
        static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var command = "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; & "
            + Literal(generator) + " -IncludeDotnetProjects -DeveloperParent "
            + Literal(dev) + " -TestOnlyTempParent " + Literal(temp) + " | ConvertTo-Json -Depth 4 -Compress";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = dev, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            Assert.True(child.ExitCode == 0, $"Generator failed: {await errors}");
            return JsonDocument.Parse(await output);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                Assert.True(child.WaitForExit(5_000), "Owned PowerShell generator did not stop.");
            }
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionProjectFolderCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitConfirmationRechecksOwnedFolderAndGit(bool addNotes)
    {
        var (_, project, temp) = await CreateOwnedProject(build: false);
        var target = Path.Combine(project, "obj");

        var scanner = new WindowsScanner(new ScanProtectionContext(temp, []));
        var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]));
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
        var finding = Assert.Single(await scanner.InspectDotnetCleanupFoldersAsync(plan));
        using var lifetime = new CancellationTokenSource();
        var selection = new ProjectFolderReviewSelection(plan, finding, lifetime.Token);
        var workflow = new InspectionProjectFolderCleanup(scanner);
        var review = Assert.IsType<ProjectFolderConfirmation>(await workflow.PrepareAsync(selection, CleanupAction.Recycle));
        Assert.Equal(target, review.FullPath);
        var notes = Path.Combine(target, "notes.txt");
        var claims = 0;
        var result = await workflow.ConfirmAsync(review, selection, CleanupAction.Recycle, _ =>
        {
            claims++;
            if (addNotes)
                File.WriteAllText(notes, "Owned notes.");
            return true;
        });
        Assert.Equal(1, claims);
        Assert.Equal(!addNotes, result is not null);
        if (result is not null)
        {
            Assert.Same(plan, result.Plan);
            Assert.True(finding.Matches(result.Snapshot.Tree));
            Assert.Equal("obj", result.Snapshot.Git.RepositoryRelativePath);
        }
        else
            Assert.Equal("Owned notes.", File.ReadAllText(notes));
        Assert.Equal(addNotes ? 6 : 5, Directory.GetFiles(target).Length);
    }

    internal static async Task<(string Root, string Project, string Temp)> CreateOwnedProject(bool build)
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT");
        Assert.True(parent is not null && Path.IsPathFullyQualified(parent)
            && !string.Equals(Path.GetPathRoot(parent), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));
        var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var git = Path.Combine(project, ".git");
        foreach (var name in new[] { "objects/info", "objects/pack", "refs/heads", "info" })
            Directory.CreateDirectory(Path.Combine(git, name));
        File.WriteAllText(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        var tree = StoreObject("tree", []);
        File.WriteAllText(Path.Combine(git, "refs", "heads", "main"), StoreObject("commit", Encoding.ASCII.GetBytes(
            $"tree {tree}\nauthor Fixture <fixture@example.invalid> 1 +0000\ncommitter Fixture <fixture@example.invalid> 1 +0000\n\nOwned fixture\n")) + "\n");
        byte[] emptyIndex = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 0];
        File.WriteAllBytes(Path.Combine(git, "index"), [.. emptyIndex, .. SHA1.HashData(emptyIndex)]);
        await GenerateOwnedProject(root, project, build);
        return (root, project, temp);

        string StoreObject(string kind, ReadOnlySpan<byte> payload)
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

    internal static async Task<(string Root, string Project, string Temp, string Unavailable)> CreateMarkedProject()
    {
        var (root, project, temp) = await CreateOwnedProject(build: true);
        // Keep the five SDK restore files in obj, and move only the generated build
        // intermediates aside in this disposable fixture. Bin still needs those restore files.
        var built = Path.Combine(project, "obj", "Debug");
        Assert.False(File.GetAttributes(built).HasFlag(FileAttributes.ReparsePoint));
        Directory.Move(built, Path.Combine(root, "fixture-build-intermediates"));
        var nested = Directory.CreateDirectory(Path.Combine(project, "nested")).FullName;
        await GenerateOwnedProject(root, nested, build: false);
        return (root, project, temp, Path.Combine(nested, "obj"));
    }

    private static async Task GenerateOwnedProject(string root, string project, bool build)
    {
        var pin = new DirectoryInfo(AppContext.BaseDirectory);
        while (pin is not null && !File.Exists(Path.Combine(pin.FullName, "DevAICleaner.slnx")))
            pin = pin.Parent;
        Assert.NotNull(pin);
        var sdkPin = Path.Combine(root, "global.json");
        if (!File.Exists(sdkPin))
            File.Copy(Path.Combine(pin.FullName, "global.json"), sdkPin);
        var marker = Path.Combine(project, "Sample.csproj");
        File.WriteAllText(marker, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var config = Path.Combine(root, "NuGet.Config");
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>");
        if (build)
            File.WriteAllText(Path.Combine(project, "Library.cs"), "public static class Library { public static int Value => 42; }");
        string[] protections = ["--disable-build-servers", "-p:ImportDirectoryBuildProps=false",
            "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false"];
        await Run(["restore", marker, "--configfile", config, "--source", feed, "--packages",
            Path.Combine(root, "packages"), "-p:NuGetAudit=false", .. protections]);
        if (build)
            await Run(["build", marker, "--configuration", "Debug", "--no-restore", .. protections]);

        async Task Run(string[] args)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet.exe")
            {
                WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            foreach (var key in new[] { "HOME", "USERPROFILE", "DOTNET_CLI_HOME", "LOCALAPPDATA", "APPDATA" })
                start.Environment[key] = home;
            start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
            start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
            using var child = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = child.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await child.WaitForExitAsync(timeout.Token);
                Assert.True(child.ExitCode == 0, $"Offline SDK fixture generation failed: {await output}{await errors}");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    Assert.True(child.WaitForExit(5_000), "Owned fixture dotnet did not stop.");
                }
            }
        }
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("permanent")]
    [InlineData("decline")]
    [InlineData("absent")]
    [InlineData("cancellation")]
    [InlineData("cancel-preparation")]
    [InlineData("expired")]
    [InlineData("action-switch")]
    [InlineData("scope-switch")]
    [InlineData("revoked")]
    [InlineData("explicit-revocation")]
    [InlineData("changed")]
    [InlineData("reentrant")]
    public async Task LocalReviewCanOnlyValidateItsOwnUnchangedSelectionOnce(string scenario)
    {
        const string folder = @"D:\Synthetic\Example\obj";
        var tree = new DotnetCleanupFolderEvidence(DotnetCleanupFolderKind.RestoreObj, folder,
            @"D:\Synthetic\Example", @"D:\Synthetic\Example", default, default, "marker", "restore", []);
        // The Scan suite exercises the real anchor, manifest and Git reads. This double
        // isolates the Desktop coordinator and does not yield Windows evidence.
        var initial = new ProjectFolderSnapshot(tree, null!, null);
        var current = initial;
        var reads = 0;
        var clock = new ReviewClock();
        var workflow = new InspectionProjectFolderCleanup((_, _, _) =>
        {
            reads++;
            return Task.FromResult<ProjectFolderSnapshot?>(current);
        }, clock);
        using var authority = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource();
        using var preparation = new CancellationTokenSource();
        var selection = new ProjectFolderReviewSelection(null!, tree, authority.Token);
        var action = scenario == "permanent" ? CleanupAction.PermanentDelete : CleanupAction.Recycle;
        var offer = Assert.IsType<ProjectFolderConfirmation>(await workflow.PrepareAsync(selection, action, preparation.Token));
        Assert.Equal(folder, offer.FullPath);
        Assert.Equal(action == CleanupAction.Recycle ? "Mover a la Papelera" : "Eliminar permanentemente", offer.ActionText);
        Assert.Contains("carpeta completa", offer.WholeFolderText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repositorio externo", offer.GitNotice, StringComparison.OrdinalIgnoreCase);
        if (scenario == "expired")
            clock.Seconds += 3600;
        if (scenario == "cancel-preparation")
            preparation.Cancel();
        var presentations = 0;

        var validated = await workflow.ConfirmAsync(scenario == "absent" ? null : offer,
            scenario == "scope-switch" ? selection with { } : selection,
            scenario == "action-switch" ? CleanupAction.PermanentDelete : action, Present, cancellation.Token);

        var allowed = scenario is "confirm" or "permanent" or "reentrant";
        Assert.Equal(allowed, validated is not null);
        if (validated is not null)
            Assert.Equal(action, validated.Action);
        Assert.Equal(scenario is "absent" or "expired" or "cancel-preparation" or "action-switch" or "scope-switch" ? 0 : 1, presentations);
        Assert.Equal(allowed || scenario == "changed" ? 2 : 1, reads);
        Assert.Null(await workflow.ConfirmAsync(offer, selection, action, _ => throw new InvalidOperationException()));

        bool Present(ProjectFolderConfirmation presentation)
        {
            Assert.Same(offer, presentation);
            presentations++;
            if (scenario == "cancellation")
                cancellation.Cancel();
            if (scenario == "revoked")
                authority.Cancel();
            if (scenario == "explicit-revocation")
                workflow.Revoke();
            if (scenario == "changed")
                current = initial with { Tree = tree with { RestoreDigest = "changed" } };
            if (scenario == "reentrant")
            {
                Assert.Null(workflow.PrepareAsync(selection, action).GetAwaiter().GetResult());
                Assert.Null(workflow.ConfirmAsync(offer, selection, action, _ => throw new InvalidOperationException())
                    .GetAwaiter().GetResult());
            }
            return scenario != "decline";
        }
    }

    private sealed class ReviewClock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}

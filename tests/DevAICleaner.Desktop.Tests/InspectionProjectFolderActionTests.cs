using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class InspectionProjectFolderActionTests
{
    [Theory]
    [InlineData("compiler", "Recycle")]
    [InlineData("compiler", "PermanentDelete")]
    [InlineData("minimal", "Recycle")]
    [InlineData("minimal", "PermanentDelete")]
    [InlineData("default", "Recycle")]
    [InlineData("default", "PermanentDelete")]
    public Task MR08CompilerProfile_ReviewsOnlyWholeBinAndDeclineNeverDispatches_MR45DefaultProfile(string profile, string actionName) =>
        ReviewsOnlyWholeBinAndDeclineNeverDispatches(profile, actionName);

    [Theory]
    [InlineData("Recycle")]
    [InlineData("PermanentDelete")]
    public Task MR68NullableProfile_ReviewsOnlyWholeBinAndDeclineNeverDispatches(string actionName) =>
        ReviewsOnlyWholeBinAndDeclineNeverDispatches("nullable", actionName);

    [Theory]
    [InlineData("Recycle")]
    [InlineData("PermanentDelete")]
    public Task MR72ImplicitProfile_ReviewsOnlyWholeBinAndDeclineNeverDispatches(string actionName) =>
        ReviewsOnlyWholeBinAndDeclineNeverDispatches("implicit", actionName);

    private static async Task ReviewsOnlyWholeBinAndDeclineNeverDispatches(string profile, string actionName)
    {
        var action = Enum.Parse<CleanupAction>(actionName);
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: profile == "minimal");
        var paired = profile is "default" or "nullable" or "implicit";
        if (profile != "minimal")
            await BuildOptionalProfile(root, project, profile);

        await OnSta(async () =>
        {
            var settings = Path.Combine(root, "settings.json");
            File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            var store = new DetectionCatalogStore(root);
            var preferences = new InspectionPreferences(() => store);
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
                Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
            var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
                new ScanProtectionContext(temp, [], settings), TimeProvider.System);
            var target = Path.Combine(project, "bin");
            var before = Snapshot();
            List<ProjectFolderConfirmation> presentations = [];
            var handoffs = 0;
            using var view = new InspectionView(scanner, null, null, null, projectFolders: new(
                scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner, (_, _, _) =>
                {
                    handoffs++;
                    throw new InvalidOperationException("Decline must not invoke even the fake transport.");
                }), (_, _, _, _, _) =>
                {
                    handoffs++;
                    throw new InvalidOperationException("Decline must not invoke even the fake disposition port.");
                }), testProjectFolderPresenter: confirmation =>
                {
                    presentations.Add(confirmation);
                    return false;
                });
            using var source = paired ? new HwndSource(new HwndSourceParameters("Unshown whole-bin review")
            {
                WindowStyle = 0, Width = 880, Height = 690
            }) : null;
            if (source is not null)
            {
                source.RootVisual = view;
                var viewport = new Rect(0, 0, 880, 690);
                view.Measure(viewport.Size);
                view.Arrange(viewport);
                view.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.SetProjectFolderViewAttached(true); // After Loaded settles; no owner window or foreground UI.
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);

            var row = Assert.Single(model.ProjectFolderGroups.SelectMany(group => group.Folders));
            Assert.Equal(target, row.FullPath);
            Assert.True(row.IsChecked);
            var finding = Assert.IsType<DotnetCleanupFolderEvidence>(row.Finding);
            Assert.Equal(DotnetCleanupFolderKind.Bin, finding.Kind);
            var diagnosis = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
            Assert.Contains(diagnosis.Lines, line =>
                line.Contains(Path.Combine(target, "Debug", "net10.0"), StringComparison.Ordinal));
            if (paired)
            {
                Assert.Equal(11, finding.Entries.Length);
                Assert.Contains(diagnosis.Lines, line =>
                    line.Contains(Path.Combine(target, "Release", "net10.0"), StringComparison.Ordinal));
            }
            if (profile is "nullable" or "implicit")
            {
                var diagnostics = diagnosis.ProjectFolders;
                Assert.Equal(new[] { "Debug", "Release" }.Select(config => Path.Combine(target, config, "net10.0")),
                    diagnostics.Select(folder => folder.FullPath).Order(StringComparer.Ordinal));
                Assert.All(diagnostics, folder => Assert.True(folder.IsBuildOutput));
            }
            Assert.Empty(model.ActionRows);
            var review = Find<Button>(view, action == CleanupAction.Recycle
                ? "InspectionReviewProjectFolderRecycle" : "InspectionReviewProjectFolderPermanent");
            var command = Assert.IsType<AsyncRelayCommand>(review.Command);
            Assert.False(review.IsDefault);
            Assert.False(review.IsEnabled);
            await command.ExecuteAsync(null);
            Assert.Empty(presentations);
            Find<Button>(view, "InspectionReviewMarkedProjectFolders").Command.Execute(null);
            Assert.Equal(target, Find<TextBox>(view, "InspectionMarkedProjectFolderPaths").Text);
            Assert.True(review.IsEnabled);
            await command.ExecuteAsync(null);

            var seen = Assert.Single(presentations);
            Assert.Equal(action, seen.Action);
            Assert.Equal(target, seen.FullPath);
            Assert.Contains(action == CleanupAction.Recycle ? "Papelera" : "permanentemente", seen.ActionText);
            Assert.Contains(action == CleanupAction.Recycle ? "después de la última comprobación" : "No se puede deshacer", seen.WholeFolderText);
            var result = Find<TextBox>(view, "InspectionProjectFolderOutcome").Text;
            Assert.StartsWith(target + "\n", result);
            Assert.Contains("No se confirmó", result);
            Assert.False(model.IsProjectFolderActionRunning);
            Assert.Equal(0, handoffs);
            // Recycle retires the preview; a fresh permanent review may be requested,
            // but must solicit a new action-specific decision instead of reusing the decline.
            Assert.Equal(action == CleanupAction.PermanentDelete, command.CanExecute(null));
            await command.ExecuteAsync(null);
            if (action == CleanupAction.PermanentDelete)
            {
                Assert.Equal(2, presentations.Count);
                Assert.Equal(seen, presentations[1]);
                Assert.NotSame(seen, presentations[1]);
            }
            else
                Assert.Single(presentations);
            Assert.Equal(0, handoffs);
            Assert.Equal(before, Snapshot());

            (string Path, string Base64)[] Snapshot() => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
        });
    }

    private static async Task BuildOptionalProfile(string root, string project, string profile)
    {
        var marker = Path.Combine(project, "Sample.csproj");
        const string explicitProfile = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>14.0</LangVersion>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """;
        var ownedMarker = profile is "default" or "nullable" or "implicit"
            ? explicitProfile.Replace("<LangVersion>14.0</LangVersion>", "", StringComparison.Ordinal)
            : explicitProfile;
        if (profile == "nullable")
            ownedMarker = ownedMarker.Replace("<ImplicitUsings>enable</ImplicitUsings>", "", StringComparison.Ordinal);
        if (profile == "implicit")
            ownedMarker = ownedMarker.Replace("<Nullable>enable</Nullable>", "", StringComparison.Ordinal);
        File.WriteAllText(marker, ownedMarker);
        File.WriteAllText(Path.Combine(project, "Library.cs"), profile switch
        {
            "implicit" => "public static class Library { public static List<string> Values => new(); }",
            "nullable" => "public static class Library { public static System.Collections.Generic.List<string>? Values => null; }",
            _ => "public static class Library { public static List<string>? Values => null; }"
        });
        // Reuse the SDK pin, empty feed, NuGet config and synthetic Git repo from CreateOwnedProject.
        string[] protections = ["--disable-build-servers", "-p:ImportDirectoryBuildProps=false",
            "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false"];
        await Run(["restore", marker, "--configfile", Path.Combine(root, "NuGet.Config"), "--source", Path.Combine(root, "feed"),
            "--packages", Path.Combine(root, "packages"), "-p:NuGetAudit=false", .. protections]);
        await Run(["build", marker, "--configuration", "Debug", "--no-restore", .. protections]);
        if (profile is "default" or "nullable" or "implicit")
            await Run(["build", marker, "--configuration", "Release", "--no-restore", .. protections]);

        async Task Run(string[] args)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet.exe")
            {
                WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, $"Offline SDK fixture generation failed: {await output}{await errors}");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    Assert.True(process.WaitForExit(5_000), "Owned fixture dotnet did not stop.");
                }
            }
        }
    }

    [Fact]
    public Task FolderControlsAreSeparateAndIdleBeforeAnAnalysis() => OnSta(async () =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var checklist = Find<ItemsControl>(view, "InspectionProjectFolderChecklist");
        var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
        var review = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        var recycle = Find<Button>(view, "InspectionReviewProjectFolderRecycle");
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Empty(checklist.Items);
        Assert.False(marks.IsDefault);
        Assert.False(marks.IsEnabled);
        Assert.False(review.IsDefault);
        Assert.False(review.IsEnabled);
        Assert.False(recycle.IsDefault);
        Assert.False(recycle.IsEnabled);
    });

    [Theory]
    [InlineData("obj", "declined", "No se confirmó el traslado a la Papelera", 0)]
    [InlineData("obj", "recycled", "Carpeta movida a la Papelera", 1)]
    [InlineData("bin", "recycled", "Carpeta movida a la Papelera", 1)]
    [InlineData("obj", "locked", "Se verificó que la carpeta original está intacta", 0)]
    [InlineData("obj", "marks-changed", "Solicitud revocada o no validada", 0)]
    [InlineData("obj", "identity-changed", "Solicitud revocada o no validada", 0)]
    [InlineData("obj", "preferences-changed", "Solicitud revocada o no validada", 0)]
    [InlineData("obj", "cancelled-in-transport", "Se verificó que la carpeta original está intacta", 1)]
    [InlineData("obj", "indeterminate", "Resultado indeterminado", 1)]
    [InlineData("bin", "batch-success", "Carpeta movida a la Papelera", 2)]
    [InlineData("bin", "batch-locked", "uso compartido", 0)]
    [InlineData("bin", "batch-uncertain", "Resultado indeterminado", 1)]
    [InlineData("bin", "batch-declined", "No se confirmó", 0)]
    public Task FolderRecycleReviewRequiresExactMarksAndReportsTheOwnedDialogOutcome(
        string kind, string scenario, string expected, int expectedDispatches) => OnSta(async () =>
    {
        var (root, project, temp, neighbor) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
        var target = Path.Combine(project, kind);
        var otherEligible = Path.Combine(project, kind == "bin" ? "obj" : "bin");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
            new ScanProtectionContext(temp, [], settings), TimeProvider.System);
        var permanentCalls = 0;
        var dispatches = 0;
        var admissions = 0;
        InspectionViewModel model = null!;
        Exception? transportFailure = null;
        var relocated = Path.Combine(root, "original-obj");
        var owner = new Window { Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
        using var view = new InspectionView(scanner, null, null, null, projectFolders: new(
            scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner, Transport),
            (_, _, _, _, _) => { permanentCalls++; throw new InvalidOperationException("Not a permanent request."); }));
        owner.Content = view;
        try
        {
            owner.Show();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            preferences.Changed += model.OnPreferencesChanged;
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            owner.UpdateLayout();

            var checklist = Find<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
            var recycle = Find<Button>(view, "InspectionReviewProjectFolderRecycle");
            var permanent = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
            var paths = Find<TextBox>(view, "InspectionMarkedProjectFolderPaths");
            var guidance = Find<TextBlock>(view, "InspectionMarkedProjectFolderAvailability");
            var recycleCommand = Assert.IsType<AsyncRelayCommand>(recycle.Command);
            var checkedTarget = Box(target);
            var uncheckedNeighbor = Box(neighbor);
            var otherBox = Box(otherEligible);
            Assert.True(checkedTarget.IsChecked);
            Assert.True(uncheckedNeighbor.IsChecked);
            Assert.True(otherBox.IsChecked);
            Assert.False(recycle.IsEnabled);
            Assert.Empty(paths.Text);

            marks.Command.Execute(null);
            Assert.Contains(neighbor, paths.Text);
            Assert.False(recycle.IsEnabled);
            Assert.False(permanent.IsEnabled);
            Assert.Contains(neighbor, guidance.Text);
            await recycleCommand.ExecuteAsync(null);
            Toggle(uncheckedNeighbor);
            marks.Command.Execute(null);
            Assert.True(recycle.IsEnabled);
            Assert.True(permanent.IsEnabled);
            Assert.Contains("todas las carpetas", guidance.Text);
            var batch = scenario.StartsWith("batch-", StringComparison.Ordinal);
            if (!batch)
            {
                Toggle(otherBox);
                Assert.False(recycle.IsEnabled); // Changing a mark retires the exact preview.
                Assert.Empty(paths.Text);
                marks.Command.Execute(null);
                Assert.Equal(target, paths.Text);
            }
            Assert.True(recycle.IsEnabled);
            Assert.True(permanent.IsEnabled);
            Assert.False(recycle.IsDefault);

            Assert.Empty(owner.OwnedWindows.Cast<Window>());
            Assert.Equal(0, dispatches);
            var before = SnapshotProject();
            using var held = scenario is "locked" or "batch-locked" ? File.Open(Path.Combine(batch ? otherEligible : target, "project.assets.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            Exception? dialogFailure = null;
            ProjectFolderConfirmationDialog? seen = null;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) =>
            {
                timeout.Stop();
                dialogFailure = new TimeoutException("The owned Recycle dialog did not settle.");
                model.StopProjectFolderCommand.Execute(null);
                foreach (var dialog in owner.OwnedWindows.Cast<Window>().OfType<ProjectFolderConfirmationDialog>().ToArray())
                    dialog.Close();
            };
            owner.Dispatcher.Hooks.OperationCompleted += RespondToOwnedDialog;
            timeout.Start();
            try { await recycleCommand.ExecuteAsync(null); }
            finally
            {
                timeout.Stop();
                owner.Dispatcher.Hooks.OperationCompleted -= RespondToOwnedDialog;
            }
            Assert.Null(dialogFailure);
            Assert.Null(transportFailure);
            Assert.NotNull(seen);
            var report = Find<TextBox>(view, "InspectionProjectFolderOutcome").Text;
            Assert.StartsWith(target + "\n", report);
            Assert.Contains(expected, report);
            if (scenario == "locked")
                Assert.Contains("uso compartido", report);
            Assert.DoesNotContain(neighbor, report);
            if (batch)
            {
                Assert.Contains(otherEligible + "\n", report);
                if (scenario == "batch-success")
                    Assert.Contains(otherEligible + "\nCarpeta movida a la Papelera", report);
                if (scenario == "batch-uncertain")
                    Assert.Contains(otherEligible + "\nNo se procesó", report);
            }
            else
                Assert.DoesNotContain(otherEligible, report);
            Assert.False(recycle.IsEnabled);
            Assert.False(model.IsProjectFolderActionRunning);
            await recycleCommand.ExecuteAsync(null); // The settled offer is not reusable.
            Assert.Equal(expectedDispatches, dispatches);
            Assert.Equal(scenario == "cancelled-in-transport" ? 0 : expectedDispatches, admissions);
            Assert.Equal(0, permanentCalls);
            Assert.Equal(before, SnapshotProject());
            if (scenario == "identity-changed")
                Assert.Equal(before.Where(entry => entry.Path.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .Select(entry => (Path.Combine(relocated, Path.GetFileName(entry.Path)), entry.Base64)), Snapshot(relocated));

            CheckBox Box(string path) => Assert.Single(VisualElements(checklist).OfType<CheckBox>(),
                box => AutomationProperties.GetName(box) == path);

            void RespondToOwnedDialog(object? sender, DispatcherHookEventArgs args)
            {
                if (seen is not null || owner.OwnedWindows.Cast<Window>().OfType<ProjectFolderConfirmationDialog>()
                    .SingleOrDefault(window => window.IsLoaded && window.IsVisible) is not { } dialog)
                    return;
                seen = dialog;
                try
                {
                    Assert.Same(owner, dialog.Owner);
                    var exact = Find<TextBox>(dialog, "ProjectFolderConfirmationPath");
                    var cancel = Find<Button>(dialog, "ProjectFolderCancel");
                    var confirm = Find<Button>(dialog, "ProjectFolderConfirmRecycle");
                    Assert.Equal(batch ? target + "\n" + otherEligible : target, exact.Text.ReplaceLineEndings("\n"));
                    Assert.True(exact.IsReadOnly);
                    Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
                    Assert.False(confirm.IsDefault);
                    Assert.Equal("Mover a la Papelera", confirm.Content);
                    Assert.Contains(Descendants(dialog).OfType<TextBlock>(),
                        text => text.Text.Contains("después de la última comprobación", StringComparison.Ordinal));
                    Assert.DoesNotContain(Descendants(dialog).OfType<Button>(), button =>
                        AutomationProperties.GetAutomationId(button) == "ProjectFolderConfirmPermanent");
                    Assert.Equal(before, SnapshotProject());
                    Assert.Equal(0, dispatches);
                    if (scenario is "declined" or "batch-declined")
                        return;
                    if (scenario == "marks-changed")
                        Assert.IsType<InspectionProjectFolderRow>(checkedTarget.DataContext).IsChecked = false;
                    if (scenario == "preferences-changed")
                        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
                    if (scenario == "identity-changed")
                    {
                        Directory.Move(target, relocated);
                        Directory.CreateDirectory(target);
                        foreach (var file in Directory.EnumerateFiles(relocated))
                            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
                    }
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error) { dialogFailure = error; }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }
        }
        finally { owner.Close(); }

        async Task<RecycleResult> Transport(ProjectFolderRecycleTarget request, Func<bool> approve, CancellationToken token)
        {
            dispatches++;
            try
            {
                Assert.Equal(dispatches == 1 ? target : otherEligible, request.Path);
                Assert.False(token.IsCancellationRequested);
                if (scenario == "cancelled-in-transport")
                {
                    await owner.Dispatcher.InvokeAsync(() => model.StopProjectFolderCommand.Execute(null));
                    Assert.True(token.IsCancellationRequested);
                    Assert.False(approve());
                    return new(RecycleStatus.Cancelled, "Synthetic cancellation");
                }
                Assert.Contains(scenario, new[] { "recycled", "indeterminate", "batch-success", "batch-uncertain" });
                Assert.True(approve()); // Exercise live scanner validation; no real Shell call in these tests.
                admissions++;
                Assert.False(approve()); // The live handoff cannot be used twice.
                return new(scenario is "recycled" or "batch-success" ? RecycleStatus.Recycled : RecycleStatus.Uncertain, "Synthetic result");
            }
            catch (Exception error)
            {
                transportFailure = error;
                throw;
            }
        }

        (string Path, string Base64)[] SnapshotProject() => Snapshot(project);

        static (string Path, string Base64)[] Snapshot(string directory) =>
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
    });

    [Fact]
    public async Task DeclinedFolderRecyclePairOutcomeHasDirectKeyboardAccess()
    {
        var (root, project, temp, neighbor) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
        string[] targets = [Path.Combine(project, "bin"), Path.Combine(project, "obj")];
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
            new ScanProtectionContext(temp, [], settings), TimeProvider.System);
        var before = SnapshotProject();

        await InspectionPathReviewTests.OnSta(async () =>
        {
            List<ProjectFolderConfirmation> presentations = [];
            var recycleCalls = 0;
            var permanentCalls = 0;
            using var view = new InspectionView(scanner, null, null, null, projectFolders: new(
                scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner, (_, _, _) =>
                {
                    recycleCalls++;
                    throw new InvalidOperationException("Decline must not invoke the Recycle port.");
                }), (_, _, _, _, _) =>
                {
                    permanentCalls++;
                    throw new InvalidOperationException("Decline must not invoke the permanent disposition port.");
                }), testProjectFolderPresenter: confirmation =>
                {
                    presentations.Add(confirmation);
                    return false;
                });
            var viewport = new Rect(0, 0, 858, 623);
            using var source = InspectionPathReviewTests.HostUnshown(view, viewport);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.SetProjectFolderViewAttached(true); // The unshown source deliberately has no owner window.
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            view.Measure(viewport.Size);
            view.Arrange(viewport);
            view.UpdateLayout();

            var checklist = Find<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
            var recycle = Find<Button>(view, "InspectionReviewProjectFolderRecycle");
            var report = Find<TextBox>(view, "InspectionProjectFolderOutcome");
            var command = Assert.IsType<AsyncRelayCommand>(recycle.Command);
            marks.Command.Execute(null);
            Assert.False(recycle.IsEnabled);
            Assert.Contains(neighbor, Find<TextBox>(view, "InspectionMarkedProjectFolderPaths").Text);
            Toggle(Assert.Single(VisualElements(checklist).OfType<CheckBox>(),
                box => AutomationProperties.GetName(box) == neighbor));
            marks.Command.Execute(null);
            Assert.True(recycle.IsEnabled);
            Assert.False(recycle.IsDefault);
            var paths = string.Join('\n', targets);
            Assert.Equal(paths, Find<TextBox>(view, "InspectionMarkedProjectFolderPaths").Text.ReplaceLineEndings("\n"));

            var scope = FocusManager.GetFocusScope(report);
            // The folder review buttons temporarily disable while the command settles.
            var search = Find<TextBox>(view, "InspectionSearch");
            Assert.Same(scope, FocusManager.GetFocusScope(search));
            FocusManager.SetFocusedElement(scope, search);
            Assert.Same(search, FocusManager.GetFocusedElement(scope));
            Assert.Empty(report.Text);
            var headingBefore = Descendants(view).OfType<Label>().SingleOrDefault(label => ReferenceEquals(label.Target, report));
            var emptyHeadingVisibility = headingBefore?.Visibility;
            var emptyReportVisibility = report.Visibility;
            Assert.False(AccessKeyManager.ProcessKey(source, "Y", isMultiple: false));
            Assert.Same(search, FocusManager.GetFocusedElement(scope));

            await command.ExecuteAsync(null);
            view.UpdateLayout();
            var confirmation = Assert.Single(presentations);
            Assert.Equal(CleanupAction.Recycle, confirmation.Action);
            Assert.Equal(paths, confirmation.FullPath);
            Assert.False(model.IsProjectFolderActionRunning);
            Assert.False(recycle.IsEnabled);
            Assert.Equal(0, recycleCalls);
            Assert.Equal(0, permanentCalls);
            Assert.Equal(before, SnapshotProject());
            const string decline = "No se confirmó el traslado a la Papelera. No se envió la carpeta a Windows.\nNo se reintentará automáticamente.";
            Assert.Equal(string.Join("\n\n", targets.Select(target => $"{target}\n{decline}")), report.Text.ReplaceLineEndings("\n"));
            Assert.Same(search, FocusManager.GetFocusedElement(scope));

            Assert.False(AccessKeyManager.ProcessKey(source, "Y", isMultiple: false)); // No second matching target.
            Assert.Same(report, FocusManager.GetFocusedElement(scope));
            var heading = Assert.Single(Descendants(view).OfType<Label>(), label => ReferenceEquals(label.Target, report));
            Assert.Equal("Resultado de carpetas de pro_yecto:", heading.Content);
            Assert.True(heading.IsVisible);
            Assert.False(heading.Focusable);
            Assert.Same(headingBefore, heading);
            Assert.Equal(Visibility.Collapsed, emptyHeadingVisibility);
            Assert.Equal(Visibility.Collapsed, emptyReportVisibility);
            Assert.True(report.IsVisible && report.Focusable && report.IsTabStop && report.IsReadOnly);
            Assert.Equal(TextWrapping.Wrap, report.TextWrapping);
            Assert.Equal(ScrollBarVisibility.Auto, report.VerticalScrollBarVisibility);
            Assert.Equal(110, report.MaxHeight);
            Assert.Equal("Rutas exactas y resultados de las carpetas", AutomationProperties.GetName(report));

            var simulate = Find<Button>(view, "InspectionSimulateMarkedProjectFolders");
            report.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            Assert.Same(simulate, FocusManager.GetFocusedElement(scope));
            simulate.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Assert.Same(report, FocusManager.GetFocusedElement(scope));
        });

        (string Path, string Base64)[] SnapshotProject() => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
    }

    [Fact]
    public async Task MR50PriorScopeKeepsTheExactReceiptUntilTheReplacementPublishesItsOwn()
    {
        var (root, project, temp, neighbor) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
        var (nextRoot, next, _) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        string[] targets = [Path.Combine(project, "bin"), Path.Combine(project, "obj")];
        var nextTarget = Path.Combine(next, "obj");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
            new ScanProtectionContext(temp, [], settings), TimeProvider.System);
        var before = SnapshotFiles();

        await InspectionPathReviewTests.OnSta(async () =>
        {
            List<ProjectFolderConfirmation> presentations = [];
            var handoffs = 0;
            Action? duringConfirmation = null;
            using var view = new InspectionView(scanner, null, null, null, projectFolders: new(
                scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner, (_, _, _) =>
                {
                    handoffs++;
                    throw new InvalidOperationException("Recycle handoff is forbidden.");
                }), (_, _, _, _, _) =>
                {
                    handoffs++;
                    throw new InvalidOperationException("Permanent handoff is forbidden.");
                }), testProjectFolderPresenter: confirmation =>
                {
                    presentations.Add(confirmation);
                    duringConfirmation?.Invoke();
                    return false;
                });
            var viewport = new Rect(0, 0, 858, 623);
            using var source = InspectionPathReviewTests.HostUnshown(view, viewport);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.SetProjectFolderViewAttached(true);
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            var prepare = Find<Button>(view, "InspectionPreviewScope");
            var analyze = Find<Button>(view, "InspectionAnalyze");
            var checklist = Find<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
            var recycle = Find<Button>(view, "InspectionReviewProjectFolderRecycle");
            var report = Find<TextBox>(view, "InspectionProjectFolderOutcome");
            var heading = Assert.Single(Descendants(view).OfType<Label>(), label => ReferenceEquals(label.Target, report));
            const string currentHeading = "Resultado de carpetas de pro_yecto:";
            const string priorHeading = "Resultado de carpetas de pro_yecto de un alcance anterior:";
            const string decline = "No se confirmó el traslado a la Papelera. No se envió la carpeta a Windows.\nNo se reintentará automáticamente.";

            try
            {
                Assert.True(model.AddRoots([project]));
                await Execute(prepare);
                await Execute(analyze);
                await Layout();
                Assert.Equal(Visibility.Collapsed, heading.Visibility);
                Assert.Empty(report.Text);
                marks.Command.Execute(null);
                Assert.False(recycle.IsEnabled);
                Toggle(Assert.Single(VisualElements(checklist).OfType<CheckBox>(),
                    box => AutomationProperties.GetName(box) == neighbor));
                marks.Command.Execute(null);
                await Execute(recycle);
                await Layout();
                Assert.Equal(string.Join("\n\n", targets.Select(target => $"{target}\n{decline}")), report.Text.ReplaceLineEndings("\n"));
                Assert.Equal(currentHeading, heading.Content);
                var prior = report.Text;

                // Revisiting the marks without invalidating the scope keeps the receipt current.
                marks.Command.Execute(null);
                Assert.True(recycle.IsEnabled);
                Assert.Equal(currentHeading, heading.Content);
                Assert.Equal(prior, report.Text);

                // Substitute the successful picker callback; focus, scope review and scan use the real view.
                Assert.True(model.AddRoots([next]));
                await Layout();
                Assert.Equal(2, roots.Items.Count);
                var afterAdd = CapturePrior();
                roots.SelectedItem = next;
                Assert.Equal(next, model.SelectedProjectRoot);
                Assert.True(focus.IsEnabled);
                focus.Command.Execute(null);
                await Layout();
                Assert.Equal(next, Assert.IsType<string>(Assert.Single(roots.Items.Cast<object>())));
                Assert.Empty(model.EffectiveScope);
                Assert.False(analyze.IsEnabled);
                Assert.Empty(checklist.Items.Cast<object>());
                var afterFocus = CapturePrior();
                await Execute(prepare);
                Assert.Equal(next, Assert.Single(model.EffectiveScope));
                await Layout();
                var afterReview = CapturePrior();
                await Execute(analyze);
                await Layout();
                Assert.StartsWith("Análisis completo.", model.StatusText);
                Assert.Equal(nextTarget, Assert.Single(VisualElements(checklist).OfType<CheckBox>()
                    .Select(AutomationProperties.GetName)));
                Assert.Equal(priorHeading, CapturePrior());
                Assert.Equal(priorHeading, afterAdd);
                Assert.Equal(priorHeading, afterFocus);
                Assert.Equal(priorHeading, afterReview);
                Assert.Same(heading, AutomationProperties.GetLabeledBy(report));
                var peer = Assert.IsType<LabelAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(heading));
                Assert.Equal("Resultado de carpetas de proyecto de un alcance anterior:", peer.GetName());
                Assert.Equal(AutomationHeadingLevel.Level2, peer.GetHeadingLevel());
                var search = Find<TextBox>(view, "InspectionSearch");
                var scope = FocusManager.GetFocusScope(report);
                FocusManager.SetFocusedElement(scope, search);
                Assert.False(AccessKeyManager.ProcessKey(source, "Y", isMultiple: false));
                Assert.Same(report, FocusManager.GetFocusedElement(scope));

                marks.Command.Execute(null);
                Assert.Equal(priorHeading, CapturePrior());
                await Execute(recycle);
                await Layout();
                Assert.Equal(currentHeading, heading.Content);
                Assert.Equal($"{nextTarget}\n{decline}", report.Text.ReplaceLineEndings("\n"));
                var nextReceipt = report.Text;

                // A decline that settles after invalidation still belongs to the initiating scope.
                duringConfirmation = () => model.RemoveRoot(next);
                marks.Command.Execute(null);
                await Execute(recycle);
                await Layout();
                Assert.Empty(model.Roots);
                Assert.Empty(model.EffectiveScope);
                Assert.False(model.IsProjectFolderActionRunning);
                Assert.True(report.IsVisible && heading.IsVisible);
                Assert.Equal(priorHeading, heading.Content);
                Assert.Equal(nextReceipt, report.Text);
                Assert.Collection(presentations,
                    first => AssertPresentation(first, string.Join('\n', targets)),
                    second => AssertPresentation(second, nextTarget),
                    third => AssertPresentation(third, nextTarget));

                string CapturePrior()
                {
                    Assert.True(report.IsVisible && heading.IsVisible);
                    Assert.Equal(prior, report.Text);
                    Assert.Equal(prior, model.ProjectFolderActionReport);
                    return Assert.IsType<string>(heading.Content);
                }
            }
            finally
            {
                Assert.Equal(0, handoffs);
                Assert.Equal(before, SnapshotFiles());
            }

            async Task Layout()
            {
                view.Measure(viewport.Size);
                view.Arrange(viewport);
                view.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                view.UpdateLayout();
            }

            static Task Execute(Button button)
            {
                var command = Assert.IsType<AsyncRelayCommand>(button.Command);
                Assert.True(command.CanExecute(null), $"Command disabled: {AutomationProperties.GetAutomationId(button)}");
                return command.ExecuteAsync(null);
            }

            static void AssertPresentation(ProjectFolderConfirmation confirmation, string paths)
            {
                Assert.Equal(CleanupAction.Recycle, confirmation.Action);
                Assert.Equal(paths, confirmation.FullPath);
            }
        });

        (string Path, string Base64)[] SnapshotFiles() => new[] { root, nextRoot }
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
    }

    private static void Toggle(CheckBox box)
    {
        var peer = Assert.IsType<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(box));
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle)).Toggle();
    }

    private static IEnumerable<DependencyObject> VisualElements(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index))
            .SelectMany(child => VisualElements(child).Prepend(child));

    [Theory]
    [InlineData("complete")]
    [InlineData("mixed")]
    [InlineData("decline-second")]
    [InlineData("stop")]
    [InlineData("marks-changed")]
    [InlineData("second-tree-changed")]
    [InlineData("git-changed")]
    [InlineData("second-git-unavailable")]
    [InlineData("partial")]
    [InlineData("ambiguous")]
    public Task MarkedProjectFolderActionsRequireExactCurrentReviewsAndReportEveryRoot(string scenario) => OnSta(async () =>
    {
        var (root, project, temp, unavailable) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
        var bin = Path.Combine(project, "bin");
        var obj = Path.Combine(project, "obj");
        var notes = Path.Combine(obj, "late.txt");
        var unavailableMarker = Path.Combine(unavailable, "project.assets.json");
        var markerBytes = File.ReadAllBytes(unavailableMarker);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        List<string> confirmations = [];
        List<string> handoffs = [];
        List<ManualPermanentCommitGate> gates = [];
        var turns = 0;
        InspectionViewModel model = null!;
        InspectionProjectFolderRow objRow = null!;
        Button stop = null!;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync,
                new InspectionProjectFolderCleanup(Observe, TimeProvider.System), Execute),
            testProjectFolderPresenter: confirmation =>
            {
                confirmations.Add(confirmation.FullPath);
                return scenario != "decline-second" || confirmation.FullPath != obj;
            });
        model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.BindPreferences(preferences);
        preferences.Changed += model.OnPreferencesChanged;
        model.SetProjectFolderViewAttached(true);
        Assert.True(model.AddRoots([project]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        await model.AnalyzeCommand.ExecuteAsync(null);

        var rows = model.ProjectFolderGroups.SelectMany(group => group.Folders).ToArray();
        Assert.Equal(new[] { bin, unavailable, obj }.Order(StringComparer.OrdinalIgnoreCase),
            rows.Select(row => row.FullPath).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(rows, row => Assert.True(row.IsChecked));
        objRow = Assert.Single(rows, row => row.FullPath == obj);
        if (scenario != "mixed")
            Assert.Single(rows, row => row.FullPath == unavailable).IsChecked = false;
        var preview = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
        var review = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        stop = Find<Button>(view, "InspectionStopProjectFolder");
        var report = Find<TextBox>(view, "InspectionProjectFolderOutcome");
        var command = Assert.IsType<AsyncRelayCommand>(review.Command);
        Assert.False(review.IsDefault);
        await command.ExecuteAsync(null); // Scanning/marking alone does not grant a review.
        Assert.Empty(confirmations);
        Assert.Empty(handoffs);
        preview.Command.Execute(null);
        Assert.Equal(scenario == "mixed" ? new[] { bin, unavailable, obj } : [bin, obj],
            Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).Paths);
        Assert.Empty(confirmations);

        if (scenario == "mixed")
        {
            Assert.False(review.IsEnabled);
            Assert.Contains("Desmarque", Find<TextBlock>(view, "InspectionMarkedProjectFolderAvailability").Text);
            await command.ExecuteAsync(null);
            Assert.Empty(confirmations);
            Assert.Empty(handoffs);
            Assert.Single(rows, row => row.FullPath == unavailable).IsChecked = false;
            Assert.False(review.IsEnabled);
            preview.Command.Execute(null);
        }

        Assert.True(review.IsEnabled);
        await command.ExecuteAsync(null);
        Assert.False(model.IsProjectFolderActionRunning);
        Assert.False(review.IsEnabled);
        if (scenario == "second-git-unavailable")
        {
            Assert.Empty(confirmations);
            Assert.Empty(handoffs);
            Assert.Contains(bin + "\nPendiente", report.Text);
            Assert.Contains(obj + "\nNo se pudo verificar", report.Text);
            Assert.Contains("Desmarque", report.Text);
        }
        else
        {
            var completed = scenario is "complete" or "mixed";
            Assert.Equal(completed || scenario == "decline-second" ? new[] { bin, obj } : [bin], confirmations);
            Assert.Equal(completed ? new[] { bin, obj } : [bin], handoffs);
            Assert.Contains(bin + "\n" + (scenario switch
            {
                "partial" => "Eliminación parcial",
                "ambiguous" => "Resultado indeterminado",
                _ => "Carpeta eliminada permanentemente"
            }), report.Text);
            Assert.Contains(obj + "\n" + (scenario switch
            {
                "complete" or "mixed" => "Carpeta eliminada permanentemente",
                "decline-second" => "No se confirmó",
                "second-tree-changed" or "git-changed" => "No se pudo verificar",
                _ => "Pendiente"
            }), report.Text);
        }
        var settled = handoffs.ToArray();
        await command.ExecuteAsync(null);
        Assert.Equal(settled, handoffs);
        foreach (var gate in gates)
            gate(() => throw new InvalidOperationException("Settled root granted another turn."));
        Assert.Equal(handoffs.Count, turns);
        Assert.DoesNotContain(unavailable, report.Text);
        Assert.Equal(markerBytes, File.ReadAllBytes(unavailableMarker));

        Task<ProjectFolderSnapshot?> Observe(ManualScanPlan plan, DotnetCleanupFolderEvidence finding, CancellationToken token) =>
            scenario == "second-git-unavailable" && finding.FullPath == obj ? Task.FromResult<ProjectFolderSnapshot?>(null)
                : scanner.ObserveProjectFolderAsync(plan, finding, token);

        Task<ProjectFolderPermanentResult> Execute(ManualScanPlan plan, ProjectFolderSnapshot snapshot,
            ManualPermanentCommitGate gate, Func<bool> consent, CancellationToken token)
        {
            var path = snapshot.Tree.FullPath;
            if (gates.Count != 0)
                gates[^1](() => throw new InvalidOperationException("Previous root still grants turns."));
            handoffs.Add(path);
            gates.Add(gate);
            Assert.Equal(handoffs, confirmations);
            gate(() =>
            {
                Assert.True(consent());
                turns++;
            });
            if (path == bin)
            {
                if (scenario == "stop")
                    stop.Command.Execute(null);
                if (scenario == "marks-changed")
                    objRow.IsChecked = false;
                if (scenario == "second-tree-changed")
                    File.WriteAllText(notes, "changed after the first handoff");
                if (scenario == "git-changed")
                    File.AppendAllText(Path.Combine(project, ".git", "config"), "\n# fixture metadata changed\n");
                if (scenario == "partial")
                    return Task.FromResult(new ProjectFolderPermanentResult(ProjectFolderPermanentStatus.Partial,
                        ManualPermanentReason.NativeFailure, 1));
                if (scenario == "ambiguous")
                    return Task.FromResult(new ProjectFolderPermanentResult(ProjectFolderPermanentStatus.Deleted,
                        ManualPermanentReason.None, 1)); // A contradictory report must not advance the batch.
            }
            return Task.FromResult(new ProjectFolderPermanentResult(ProjectFolderPermanentStatus.Deleted,
                ManualPermanentReason.None, snapshot.Tree.Entries.Length));
        }
    });

    [Theory]
    [InlineData("obj", "deleted", "Carpeta eliminada permanentemente", 6)]
    [InlineData("bin", "deleted", "Carpeta eliminada permanentemente", 6)]
    [InlineData("obj", "decline", "No se confirmó", 0)]
    [InlineData("obj", "protect", "No se inició", 0)]
    [InlineData("obj", "settings", "No se inició", 0)]
    [InlineData("obj", "selection", "Eliminación rechazada", 0)]
    [InlineData("obj", "uncheck-in-dialog", "No se inició", 0)]
    [InlineData("obj", "detach", "Eliminación rechazada", 0)]
    [InlineData("obj", "dispose", "Eliminación rechazada", 0)]
    [InlineData("obj", "scope", "Eliminación rechazada", 0)]
    [InlineData("obj", "partial", "Eliminación parcial", 1)]
    [InlineData("obj", "indeterminate", "Resultado indeterminado", 1)]
    [InlineData("obj", "supplement-failed", "", 0)]
    [InlineData("obj", "supplement-cancelled", "", 0)]
    [InlineData("obj", "supplement-superseded", "", 0)]
    [InlineData("obj", "parent-scope", "", 0)]
    [InlineData("obj", "multiple-roots", "", 0)]
    public Task BoundReviewInvokesOnlyTheExactPermanentOperationAndReportsItsOutcome(
        string kind, string scenario, string message, int confirmed) => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: kind == "bin");
        var owned = Path.Combine(project, kind);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var workerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviews = 0;
        var handoffs = 0;
        var admitted = 0;
        ManualPermanentCommitGate? retiredGate = null;
        var finds = 0;
        InspectionDiagnosis? legacyDiagnosis = null;
        ImmutableArray<InspectionRow> legacyRows = [];
        ImmutableArray<ScanOmission> legacyOmissions = [];
        var dispatcher = Dispatcher.CurrentDispatcher;
        InspectionViewModel model = null!;
        InspectionProjectFolderRow? rowToUncheck = null;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(FindFolders, new InspectionProjectFolderCleanup(scanner), Execute),
            testProjectFolderPresenter: Present);
        model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.BindPreferences(preferences);
        preferences.Changed += model.OnPreferencesChanged;
        model.SetProjectFolderViewAttached(true); // No owner, window launch, or native action in this suite.
        if (scenario == "multiple-roots")
        {
            var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            Assert.True(model.AddRoots([project, other]));
        }
        else
            Assert.True(model.AddRoots(scenario == "parent-scope" ? [root] : [project]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        await model.AnalyzeCommand.ExecuteAsync(null);

        var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
        var button = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        var command = Assert.IsType<AsyncRelayCommand>(button.Command);
        Assert.Null(model.ProjectFolderPreview);
        Assert.False(button.IsEnabled);
        Assert.Equal(0, reviews);
        if (message.Length == 0)
        {
            if (scenario is "supplement-cancelled" or "supplement-superseded" or "parent-scope")
            {
                Assert.Empty(model.ProjectFolderGroups);
                Assert.False(marks.IsEnabled);
            }
            else
            {
                Assert.True(marks.IsEnabled);
                marks.Command.Execute(null);
                Assert.Equal(owned, Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).PathsText);
                Assert.False(button.IsEnabled);
            }
            await command.ExecuteAsync(null);
            Assert.Equal(0, handoffs);
            Assert.Equal(0, reviews);
            Assert.True(Directory.Exists(owned));
            if (scenario == "multiple-roots")
                Assert.Equal(0, finds);
            else
                Assert.Equal(1, finds);
            if (scenario is "supplement-failed" or "supplement-cancelled")
            {
                Assert.NotNull(legacyDiagnosis);
                Assert.Same(legacyDiagnosis, model.Diagnostics);
                Assert.NotEmpty(legacyRows);
                Assert.Equal(legacyRows, model.VisibleRows);
                Assert.Equal(legacyOmissions, model.Omissions);
            }
            if (scenario == "supplement-superseded")
            {
                Assert.Equal(CleanMode.General, model.Mode);
                Assert.Null(model.Diagnostics);
                Assert.Empty(model.VisibleRows);
            }
            return;
        }
        Assert.NotEmpty(model.ProjectFolderGroups);
        var row = Assert.Single(model.ProjectFolderGroups.SelectMany(group => group.Folders), folder => folder.FullPath == owned);
        rowToUncheck = row;
        Assert.True(row.IsChecked);
        if (kind == "bin")
        {
            var covered = Path.Combine(owned, "Debug", "net10.0");
            Assert.Contains(model.Diagnostics!.Lines, line => line.Contains(covered, StringComparison.Ordinal));
            Assert.DoesNotContain(model.ProjectFolderGroups.SelectMany(group => group.Folders), folder => folder.FullPath == covered);
        }
        Assert.Empty(model.ActionRows);
        await command.ExecuteAsync(new { FullPath = owned }); // A supplied path cannot replace a live preview.
        Assert.Equal(0, reviews);

        foreach (var other in model.ProjectFolderGroups.SelectMany(group => group.Folders).Where(folder => !ReferenceEquals(row, folder)))
            other.IsChecked = false;
        marks.Command.Execute(null);
        Assert.Equal(owned, Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).PathsText);
        row.IsChecked = false;
        Assert.False(button.IsEnabled);
        Assert.Null(model.ProjectFolderPreview);
        await command.ExecuteAsync(null);
        Assert.Equal(0, reviews);
        row.IsChecked = true;
        Assert.False(button.IsEnabled);
        marks.Command.Execute(null);
        Assert.True(button.IsEnabled);
        var run = command.ExecuteAsync(null);
        var noHandoff = scenario is "decline" or "protect" or "settings" or "uncheck-in-dialog";
        if (!noHandoff)
        {
            await Task.WhenAny(workerStarted.Task, run);
            try
            {
                Assert.True(workerStarted.Task.IsCompletedSuccessfully, model.ProjectFolderActionReport);
                Assert.False(model.AnalyzeCommand.CanExecute(null));
                Assert.False(model.PrepareScopeCommand.CanExecute(null));
                await command.ExecuteAsync(null);
                Assert.Equal(1, handoffs);
                if (scenario == "selection")
                    row.IsChecked = false;
                if (scenario == "detach")
                    view.DataContext = null;
                if (scenario == "dispose")
                    model.Dispose();
                if (scenario == "scope")
                    model.RemoveRoot(project);
                if (scenario is "partial" or "indeterminate")
                    Find<Button>(view, "InspectionStopProjectFolder").Command.Execute(null);
            }
            finally { resume.TrySetResult(); }
        }
        await run;
        retiredGate?.Invoke(() => throw new InvalidOperationException("A retired review must never grant another turn."));
        Assert.Equal(1, reviews);
        Assert.Equal(noHandoff ? 0 : 1, handoffs);
        Assert.Equal(scenario == "deleted" ? 1 : scenario is "partial" or "indeterminate" ? 1 : 0, admitted);
        if (scenario == "detach")
            view.DataContext = model;
        var outcome = Find<TextBox>(view, "InspectionProjectFolderOutcome");
        Assert.StartsWith(owned + "\n", outcome.Text);
        Assert.Contains(message, outcome.Text);
        if (handoffs != 0)
            Assert.Contains($"confirmadas: {confirmed}.", outcome.Text);
        Assert.True(Directory.Exists(owned)); // The fake records only authority turns.

        async Task<ImmutableArray<DotnetCleanupFolderEvidence>> FindFolders(ManualScanPlan plan, CancellationToken token)
        {
            finds++;
            legacyDiagnosis = model.Diagnostics;
            legacyRows = model.VisibleRows;
            legacyOmissions = model.Omissions;
            if (scenario == "supplement-failed")
                throw new IOException("Synthetic supplemental failure.");
            var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan, token);
            if (scenario == "supplement-cancelled")
                model.CancelScanCommand.Execute(null);
            if (scenario == "supplement-superseded")
                model.Mode = CleanMode.General;
            return findings;
        }

        bool Present(ProjectFolderConfirmation confirmation)
        {
            reviews++;
            Assert.Equal(owned, confirmation.FullPath);
            Assert.Equal("Eliminar permanentemente", confirmation.ActionText);
            Assert.Contains("No se puede deshacer", confirmation.WholeFolderText);
            Assert.Contains("repositorio externo", confirmation.GitNotice);
            if (scenario == "protect")
                Assert.True(model.ProtectPath(owned));
            if (scenario == "settings")
                preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
            if (scenario == "uncheck-in-dialog")
                Assert.IsType<InspectionProjectFolderRow>(rowToUncheck).IsChecked = false;
            return scenario != "decline";
        }

        Task<ProjectFolderPermanentResult> Execute(ManualScanPlan plan, ProjectFolderSnapshot snapshot,
            ManualPermanentCommitGate gate, Func<bool> hasLiveConsent, CancellationToken token)
        {
            handoffs++;
            retiredGate = gate;
            Assert.Equal(owned, snapshot.Tree.FullPath);
            Assert.Equal(kind, snapshot.Git.RepositoryRelativePath);
            return Task.Run<ProjectFolderPermanentResult>(async () =>
            {
                Assert.False(dispatcher.CheckAccess());
                if (scenario is "partial" or "indeterminate")
                    gate(RecordDisposition);
                workerStarted.SetResult();
                await resume.Task;
                gate(RecordDisposition);
                return scenario switch
                {
                    "partial" => new(ProjectFolderPermanentStatus.Partial, ManualPermanentReason.Cancelled, 1),
                    "indeterminate" => new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified, 1),
                    _ when token.IsCancellationRequested => new(ProjectFolderPermanentStatus.Refused, ManualPermanentReason.Cancelled, 0),
                    _ => new(ProjectFolderPermanentStatus.Deleted, ManualPermanentReason.None, snapshot.Tree.Entries.Length)
                };

                void RecordDisposition()
                {
                    if (hasLiveConsent())
                        admitted++;
                }
            });
        }
    });

    [Theory]
    [InlineData("obj", "confirm")]
    [InlineData("bin", "confirm")]
    [InlineData("both", "confirm")]
    [InlineData("obj", "close")]
    [InlineData("bin", "changed")]
    [InlineData("obj", "ignore")]
    public Task OwnedFolderWorkflowUsesTheVisibleDialogAndRealPermanentDisposition(string kind, string scenario) => OnSta(async () =>
    {
        var fixtureParent = Path.GetFullPath(Assert.IsType<string>(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")));
        var drive = new DriveInfo(Path.GetPathRoot(fixtureParent)!);
        Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), drive.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat);
        for (var directory = new DirectoryInfo(fixtureParent); directory is not null; directory = directory.Parent)
            Assert.False(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));

        var (root, project, temp) = kind == "both"
            ? await CreateBothAsync()
            : await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: kind == "bin");
        string[] targets = kind == "both" ? [Path.Combine(project, "bin"), Path.Combine(project, "obj")]
            : [Path.Combine(project, kind)];
        var owned = targets[0];
        var late = Path.Combine(owned, "created-after-review.txt");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        var catalog = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
            new ScanProtectionContext(temp, [], settings), TimeProvider.System);
        var before = SnapshotProject();
        var calls = 0;
        List<ProjectFolderPermanentResult> nativeResults = [];
        using var view = new InspectionView(scanner, null, null, null, projectFolders: new(
            scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
            ExecuteOwnedOnly));
        var owner = new Window
        {
            Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            owner.Show();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            preferences.Changed += model.OnPreferencesChanged;
            model.Mode = CleanMode.AiDev;
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);

            var review = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
            Assert.Null(model.ProjectFolderPreview);
            Assert.False(review.IsEnabled);
            var rows = model.ProjectFolderGroups.SelectMany(group => group.Folders).ToArray();
            foreach (var target in targets)
                Assert.True(Assert.Single(rows, row => row.FullPath == target).IsChecked);
            foreach (var row in rows.Where(row => !targets.Contains(row.FullPath)))
                row.IsChecked = false;
            Find<Button>(view, "InspectionReviewMarkedProjectFolders").Command.Execute(null);
            Assert.Equal(targets, Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).Paths);
            Assert.True(review.IsEnabled);

            var hooks = owner.Dispatcher.Hooks;
            Exception? dialogFailure = null;
            var inspectedDialogs = 0;
            ProjectFolderConfirmationDialog? lastDialog = null;
            var watchdogExpired = false;
            var abort = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            abort.Tick += (_, _) =>
            {
                abort.Stop();
                watchdogExpired = true;
                model.StopProjectFolderCommand.Execute(null);
                foreach (var dialog in owner.OwnedWindows.Cast<Window>().OfType<ProjectFolderConfirmationDialog>().ToArray())
                    dialog.Close();
            };
            hooks.OperationCompleted += RespondToOwnedDialog;
            abort.Start();
            try { await Assert.IsType<AsyncRelayCommand>(review.Command).ExecuteAsync(null); }
            finally
            {
                abort.Stop();
                hooks.OperationCompleted -= RespondToOwnedDialog;
            }
            Assert.Null(dialogFailure);
            Assert.Equal(targets.Length, inspectedDialogs);
            Assert.Equal(scenario == "ignore", watchdogExpired);
            var result = Find<TextBox>(view, "InspectionProjectFolderOutcome").Text;
            Assert.StartsWith(owned + "\n", result);
            Assert.False(model.IsProjectFolderActionRunning);
            Assert.Equal(scenario == "confirm" ? targets.Length : 0, calls);
            Assert.Equal(calls, nativeResults.Count);
            foreach (var target in targets)
                Assert.True((scenario != "confirm") == Directory.Exists(target), $"{target}\n{result}");
            Assert.All(nativeResults, native => Assert.Equal(ProjectFolderPermanentStatus.Deleted, native.Status));
            Assert.Contains(scenario switch
            {
                "confirm" => "Carpeta eliminada permanentemente.",
                "close" => "No se confirmó",
                _ => "No se inició la eliminación."
            }, result);

            if (kind == "both")
                Assert.Contains(targets[1] + "\nCarpeta eliminada permanentemente.", result);
            var expected = before.Where(entry => scenario != "confirm" || !IsInside(entry.Path, targets));
            if (scenario == "changed")
                expected = expected.Append((late, Convert.ToBase64String("late fixture file"u8)));
            Assert.Equal(expected.OrderBy(entry => entry.Path, StringComparer.Ordinal), SnapshotProject());

            void RespondToOwnedDialog(object? sender, DispatcherHookEventArgs args)
            {
                if (owner.OwnedWindows.Cast<Window>().OfType<ProjectFolderConfirmationDialog>()
                    .SingleOrDefault(window => window.IsLoaded && window.IsVisible) is not { } dialog ||
                    ReferenceEquals(lastDialog, dialog))
                    return;
                lastDialog = dialog;
                try
                {
                    var target = targets[inspectedDialogs++];
                    Assert.Same(owner, dialog.Owner);
                    var path = Find<TextBox>(dialog, "ProjectFolderConfirmationPath");
                    var cancel = Find<Button>(dialog, "ProjectFolderCancel");
                    var confirm = Find<Button>(dialog, "ProjectFolderConfirmPermanent");
                    Assert.Equal(target, path.Text);
                    Assert.True(path.IsReadOnly);
                    Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
                    Assert.False(confirm.IsDefault);
                    Assert.True(Directory.Exists(target));
                    Assert.Equal(before.Where(entry => !IsInside(entry.Path, targets.Take(calls))), SnapshotProject());
                    if (scenario == "ignore")
                        return;
                    if (scenario == "close")
                        dialog.Close();
                    else
                    {
                        if (scenario == "changed")
                        {
                            using var changed = new FileStream(late, FileMode.CreateNew);
                            changed.Write("late fixture file"u8);
                        }
                        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                }
                catch (Exception error)
                {
                    dialogFailure = error;
                    if (dialog.IsVisible)
                        dialog.Close();
                }
            }
        }
        finally { owner.Close(); }

        async Task<ProjectFolderPermanentResult> ExecuteOwnedOnly(ManualScanPlan plan, ProjectFolderSnapshot snapshot,
            ManualPermanentCommitGate gate, Func<bool> consent, CancellationToken token)
        {
            Assert.Equal("confirm", scenario);
            var target = targets[calls++];
            Assert.Equal(target, snapshot.Tree.FullPath);
            Assert.Equal(project, snapshot.Tree.ProjectPath);
            Assert.Equal(Path.GetFileName(target), snapshot.Git.RepositoryRelativePath);
            var result = await scanner.DeleteProjectFolderPermanentAsync(plan, snapshot, gate, consent, token);
            nativeResults.Add(result);
            return result;
        }

        static bool IsInside(string path, IEnumerable<string> targetFolders) => targetFolders.Any(target =>
            path.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.Ordinal));

        static async Task<(string Root, string Project, string Temp)> CreateBothAsync()
        {
            var (root, project, temp, _) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
            return (root, project, temp);
        }

        (string Path, string Base64)[] SnapshotProject() => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
    });

    [Fact]
    public Task DialogUsesCancelFocusAndExactCopyablePathWithoutAnAffirmativeDefault() => OnSta(async () =>
    {
        var path = @"D:\Synthetic\" + new string('a', 200) + @"\obj";
        var dialog = new ProjectFolderConfirmationDialog(new(path, "Eliminar permanentemente",
            "Carpeta completa. No se puede deshacer.", "Repositorio externo.", CleanupAction.PermanentDelete));
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var cancel = Find<Button>(dialog, "ProjectFolderCancel");
            var confirm = Find<Button>(dialog, "ProjectFolderConfirmPermanent");
            var fullPath = Find<TextBox>(dialog, "ProjectFolderConfirmationPath");
            Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
            Assert.True(cancel.IsCancel);
            Assert.False(confirm.IsDefault);
            Assert.Null(dialog.DialogResult);
            Assert.True(fullPath.IsReadOnly && fullPath.IsTabStop);
            fullPath.SelectAll();
            Assert.Equal(path, fullPath.SelectedText);
        }
        finally { dialog.Close(); }
    });

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

    private static async Task OnSta(Func<Task> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await check(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}

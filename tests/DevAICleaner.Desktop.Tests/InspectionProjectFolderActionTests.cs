using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class InspectionProjectFolderActionTests
{
    [Fact]
    public Task FolderControlsAreSeparateAndIdleBeforeAnAnalysis() => OnSta(async () =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var checklist = Find<ItemsControl>(view, "InspectionProjectFolderChecklist");
        var marks = Find<Button>(view, "InspectionReviewMarkedProjectFolders");
        var review = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Empty(checklist.Items);
        Assert.False(marks.IsDefault);
        Assert.False(marks.IsEnabled);
        Assert.False(review.IsDefault);
        Assert.False(review.IsEnabled);
    });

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
            "Carpeta completa. No se puede deshacer.", "Repositorio externo."));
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

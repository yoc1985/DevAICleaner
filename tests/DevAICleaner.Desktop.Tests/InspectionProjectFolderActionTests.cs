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
    public Task FolderControlsAreSeparateAndIdleBeforeAnExplicitSelection() => OnSta(async () =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var picker = Find<ComboBox>(view, "InspectionProjectFolderPicker");
        var review = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.False(picker.IsEditable);
        Assert.Equal(-1, picker.SelectedIndex);
        Assert.False(review.IsDefault);
        Assert.False(review.IsEnabled);
    });

    [Theory]
    [InlineData("obj", "deleted", "Carpeta eliminada permanentemente", 6)]
    [InlineData("bin", "deleted", "Carpeta eliminada permanentemente", 6)]
    [InlineData("obj", "decline", "No se confirmó", 0)]
    [InlineData("obj", "protect", "No se inició", 0)]
    [InlineData("obj", "settings", "No se inició", 0)]
    [InlineData("obj", "selection", "Eliminación rechazada", 0)]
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

        var picker = Find<ComboBox>(view, "InspectionProjectFolderPicker");
        var button = Find<Button>(view, "InspectionReviewProjectFolderPermanent");
        var command = Assert.IsType<AsyncRelayCommand>(button.Command);
        Assert.Null(picker.SelectedItem);
        Assert.False(button.IsEnabled);
        Assert.Equal(0, reviews);
        if (message.Length == 0)
        {
            Assert.Empty(picker.Items);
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
        Assert.True(picker.HasItems, model.StatusText + " " + string.Join("; ", model.Diagnostics?.Lines ?? []));
        var finding = Assert.Single(picker.Items.Cast<DotnetCleanupFolderEvidence>());
        Assert.Equal(owned, finding.FullPath);
        Assert.Empty(model.ActionRows);
        var forged = finding with { };
        model.SelectedProjectFolder = forged;
        await command.ExecuteAsync(null);
        Assert.Equal(0, reviews);

        picker.SelectedItem = finding;
        Assert.True(button.IsEnabled);
        var run = command.ExecuteAsync(null);
        if (scenario is not ("decline" or "protect" or "settings"))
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
                    picker.SelectedItem = null;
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
        Assert.Equal(scenario is "decline" or "protect" or "settings" ? 0 : 1, handoffs);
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

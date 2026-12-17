using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Cleanup;

public sealed class ManualCleanupWorkflowTests
{
    [Fact]
    public Task OnlyComposedActionBecomesInteractiveAfterCompleteFolderScan() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var view = fixture.CreateView(recycle: new Operation());
        var recycle = Find<Button>(view, "InspectionRecycle");
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.False(recycle.IsEnabled);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        Assert.True(recycle.IsEnabled);
        var delete = Find<Button>(view, "InspectionPermanentDeleteUnavailable");
        Assert.False(delete.IsEnabled);
        Assert.Null(delete.Command);
        Assert.False(recycle.IsDefault);
    });

    [Theory]
    [InlineData(false, "Fallido", "Archivo en uso.")]
    [InlineData(true, "Omitido", "El archivo cambió.")]
    public Task MixedBatchUsesOriginalObjectsAndRetainsFailureBetweenSuccesses(
        bool skip, string refusalLabel, string refusalReason) => OnSta(async () =>
    {
        using var fixture = new Fixture("a.tmp", "b.tmp", "c.tmp");
        var recycle = new Operation();
        var delete = new Operation();
        CleanupReview? frozen = null;
        using var view = fixture.CreateView(recycle, delete, binding =>
        {
            Assert.Null(frozen);
            frozen = binding.Review;
            Assert.Equal(CleanupAction.PermanentDelete, frozen.Action);
            Assert.Equal("No se puede deshacer", frozen.Warning);
            Assert.Same(fixture.Preferences.Snapshot, frozen.Configuration);
            return true;
        });
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        await model.SimulateCommand.ExecuteAsync(null);
        Assert.Equal(3, Assert.IsType<SimulationPreview>(model.Preview).CurrentCount);
        Assert.Null(frozen);
        Assert.Empty(delete.Calls);
        Assert.Empty(recycle.Calls);

        model.Search = "a.tmp";
        var picked = model.ActionRows.Select(row => row.Observation.Original).ToArray();
        delete.Execute = (index, plan, original, admission) =>
        {
            Assert.Same(frozen!.Plan, plan);
            Assert.Same(picked[index], original);
            Assert.Same(frozen.Entries[index].Original, original);
            return index == 1
                ? Task.FromResult(new CleanupFileResult(skip ? CleanupFileState.Skipped : CleanupFileState.Failed, refusalReason))
                : Complete(admission);
        };
        await ClickAsync(Find<Button>(view, "InspectionPermanentDelete"));
        Assert.Equal(3, delete.Calls.Count);
        Assert.Empty(recycle.Calls);
        Assert.Equal(2, frozen!.Entries.Count(entry => entry.Hidden));
        Assert.Equal(picked.Select(item => item!.FullPath), frozen.Entries.Select(entry => entry.FullPath));
        var report = Assert.IsType<CleanupBatchReport>(model.LastCleanup);
        Assert.Equal(new[] { "Eliminado", refusalLabel, "Eliminado" }, report.Entries.Select(entry => entry.Status));
        var failed = report.Entries[1];
        Assert.Equal(picked[1]!.FullPath, failed.FullPath);
        Assert.Equal(refusalReason, failed.Reason);
        Assert.Null(model.Preview);
        Assert.Equal(failed.FullPath, Assert.Single(model.ActionRows).FullPath);
        model.Search = "";
        Assert.Equal(failed.FullPath, Assert.Single(model.VisibleRows).FullPath);
        await model.SimulateCommand.ExecuteAsync(null);
        Assert.Same(report, model.LastCleanup);
        await Dispatcher.Yield(DispatcherPriority.Background);
        var tab = Find<TabItem>(view, "InspectionCleanupReport");
        Assert.True(tab.IsSelected);
        Find<ListBox>(tab, "InspectionCleanupOutcomes").SelectedIndex = 1;
        await Dispatcher.Yield(DispatcherPriority.Background);
        var detail = Find<TextBox>(tab, "InspectionCleanupOutcomeDetail");
        Assert.True(detail.IsReadOnly);
        Assert.Contains(failed.FullPath, detail.Text);
        Assert.Contains(failed.Reason, detail.Text);
        fixture.AssertIntact();
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("marks")]
    [InlineData("preferences")]
    [InlineData("settings on disk")]
    [InlineData("view detached")]
    public Task OpenReviewCannotAuthorizeAfterCancelOrInvalidation(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var op = new Operation();
        InspectionView? testView = null;
        CleanupReviewBinding? opened = null;
        using var view = fixture.CreateView(op, presenter: binding =>
        {
            opened = binding;
            var model = Assert.IsType<InspectionViewModel>(testView!.DataContext);
            Assert.False(model.SimulateCommand.CanExecute(null));
            Assert.True(binding.CanConfirm);
            switch (change)
            {
                case "cancel": return false;
                case "marks": model.ClearSelectionCommand.Execute(null); break;
                case "preferences": fixture.Preferences.Update(new(RuleEditorChange.Checking, null, binding.Review.Configuration, null)); break;
                case "settings on disk": fixture.WriteSettings(disabled: true); break;
                case "view detached": testView.DataContext = null; break;
            }
            if (change != "settings on disk")
                Assert.False(binding.CanConfirm);
            return true;
        });
        testView = view;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        await ClickAsync(Find<Button>(view, "InspectionRecycle"));
        Assert.NotNull(opened);
        Assert.True(opened.IsInvalidated);
        Assert.Empty(op.Calls);
        if (change == "settings on disk")
            Assert.All(Assert.IsType<CleanupBatchReport>(model.LastCleanup).Entries,
                entry => Assert.Equal("No procesado", entry.Status));
        else
            Assert.Null(model.LastCleanup);
        if (change == "cancel")
            Assert.Single(model.ActionRows);
        fixture.AssertIntact();
    });

    [Fact]
    public Task IncompleteAndUnitScopesCannotEnterCleanup() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var op = new Operation();
        using var view = fixture.CreateView(recycle: op, presenter: _ => throw new InvalidOperationException());
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([fixture.Scope, Path.Combine(fixture.Scope, "missing")]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains("parcial", model.StatusText, StringComparison.OrdinalIgnoreCase);
        model.SelectVisibleCommand.Execute(null);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        await model.RecycleCommand.ExecuteAsync(null);
        model.ScopeKind = ManualScopeKind.Volumes;
        Assert.False(model.RecycleCommand.CanExecute(null));
        await model.RecycleCommand.ExecuteAsync(null); // no scan or whole drive grant
        Assert.Empty(op.Calls);
        Assert.Null(model.LastCleanup);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConfirmationShowsExactLongPathWithCancelDefaultAndNoDestructiveDefault(bool delete) => OnSta(async () =>
    {
        using var fixture = new Fixture(string.Concat(Enumerable.Repeat(@"synthetic-segment\", 14)) + "last.tmp");
        var op = new Operation { Refuse = "No disponible para este tipo de ruta." };
        var tested = false;
        using var view = fixture.CreateView(delete ? null : op, delete ? op : null, binding =>
        {
            using var _ = new UnshownDialog(binding, out var dialog);
            Assert.Equal(delete ? "Eliminar permanentemente" : "Mover a la Papelera", dialog.Title);
            Assert.Equal(delete ? "No se puede deshacer" : "", dialog.Warning.Text);
            Assert.True(dialog.CancelButton.IsDefault);
            Assert.True(dialog.CancelButton.IsCancel);
            Assert.Same(dialog.CancelButton, FocusManager.GetFocusedElement(dialog));
            Assert.False(dialog.ActionButton.IsDefault);
            Assert.False(dialog.ActionButton.IsCancel);
            Assert.False(dialog.ActionButton.IsEnabled);
            Assert.True(dialog.Detail.IsReadOnly);
            var selected = Assert.IsType<CleanupReviewEntry>(dialog.Paths.SelectedItem);
            Assert.True(selected.FullPath.Length > 260);
            Assert.Contains(selected.FullPath, dialog.Detail.Text);
            Assert.Contains(op.Refuse, dialog.Detail.Text);
            tested = true;
            return true; // An affirmative presenter cannot override unavailable rows.
        });
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        await ClickAsync(Find<Button>(view, delete ? "InspectionPermanentDelete" : "InspectionRecycle"));
        Assert.True(tested);
        Assert.Empty(op.Calls);
        Assert.Null(model.LastCleanup);
        fixture.AssertIntact();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StopsNewWorkButAwaitsInFlightAndKeepsReport(bool closeOwner) => OnSta(async () =>
    {
        using var fixture = new Fixture("a.tmp", "b.tmp");
        var dispatcher = Dispatcher.CurrentDispatcher;
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<CleanupFileResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken workerToken = default;
        var recycle = new Operation
        {
            Execute = (_, _, _, admission) => Task.Run(async () =>
            {
                workerToken = admission.CancellationToken;
                Assert.False(dispatcher.CheckAccess());
                Assert.True(admission.TryCommit(() =>
                {
                    dispatcher.VerifyAccess();
                    began.SetResult();
                }));
                return await release.Task;
            })
        };
        var delete = new Operation();
        using var view = fixture.CreateView(recycle, delete, _ => true);
        var owner = closeOwner ? new Window { Content = view } : null;
        var closed = false;
        if (owner is not null)
            owner.Closed += (_, _) => closed = true;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        try
        {
            await fixture.ScanAsync(model);
            model.SelectVisibleCommand.Execute(null);
            var pending = ClickAsync(Find<Button>(view, "InspectionRecycle"));
            await began.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (owner is not null)
            {
                Assert.Same(owner, Window.GetWindow(view));
                owner.Close();
                Assert.False(closed);
            }
            else
                model.StopCleanupCommand.Execute(null);
            Assert.True(workerToken.IsCancellationRequested);
            Assert.False(model.PermanentDeleteCommand!.CanExecute(null));
            await model.PermanentDeleteCommand.ExecuteAsync(null);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.False(pending.IsCompleted);
            release.SetResult(new(CleanupFileState.Completed, "Confirmado por el adaptador de prueba."));
            await pending;
            Assert.Single(recycle.Calls);
            Assert.Empty(delete.Calls);
            var report = Assert.IsType<CleanupBatchReport>(model.LastCleanup);
            Assert.Equal(new[] { "Movido a la Papelera", "No procesado" }, report.Entries.Select(entry => entry.Status));
            Assert.Contains("usuario", report.Entries[1].Reason);
            Assert.Equal(report.Entries[1].FullPath, Assert.Single(model.ActionRows).FullPath);
            fixture.AssertIntact();
            if (owner is not null)
            {
                owner.Close();
                Assert.True(closed);
            }
        }
        finally
        {
            release.TrySetResult(new(CleanupFileState.Uncertain, "Prueba interrumpida."));
            if (owner is not null && !closed)
                owner.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidationDuringPreparationRefusesDispatcherCommit(bool changeSettingsOnDisk) => OnSta(async () =>
    {
        using var fixture = new Fixture("a.tmp", "b.tmp");
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var op = new Operation
        {
            Execute = async (_, _, _, admission) =>
            {
                preparing.SetResult();
                await proceed.Task;
                // This fake models the production adapter's separate external-policy recheck.
                if (changeSettingsOnDisk)
                    Assert.False(await fixture.Preferences.CheckAsync(admission.CancellationToken));
                Assert.True(admission.CancellationToken.IsCancellationRequested);
                return ResultAfterCommit(admission, new(CleanupFileState.Completed, "No se debería ejecutar."),
                    () => ++attempts);
            }
        };
        using var view = fixture.CreateView(op, presenter: _ => true);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        var pending = ClickAsync(Find<Button>(view, "InspectionRecycle"));
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (changeSettingsOnDisk)
            fixture.WriteSettings(disabled: true);
        else
            model.ClearSelectionCommand.Execute(null);
        proceed.SetResult();
        await pending;
        Assert.Equal(0, attempts);
        Assert.Single(op.Calls);
        Assert.All(Assert.IsType<CleanupBatchReport>(model.LastCleanup).Entries, entry => Assert.Equal("No procesado", entry.Status));
        Assert.Empty(model.ActionRows);
        fixture.AssertIntact();
    });

    [Fact]
    public Task AdmissionCannotBeUsedTwiceOrAfterOperationSettles() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        CleanupItemAdmission? first = null;
        var op = new Operation
        {
            Execute = async (_, _, _, admission) =>
            {
                first = admission;
                var accepted = await Complete(admission);
                var duplicate = await Complete(admission);
                Assert.Equal(CleanupFileState.NotProcessed, duplicate.State);
                return accepted;
            }
        };
        using var view = fixture.CreateView(op, presenter: _ => true);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        await ClickAsync(Find<Button>(view, "InspectionRecycle"));
        Assert.Equal("Movido a la Papelera", Assert.Single(Assert.IsType<CleanupBatchReport>(model.LastCleanup).Entries).Status);
        Assert.NotNull(first);
        Assert.Equal(CleanupFileState.NotProcessed, (await Complete(first)).State);
        fixture.AssertIntact();
    });

    [Theory]
    [InlineData("uncertain", "Fallido · resultado indeterminado")]
    [InlineData("unsupported success", "Fallido · resultado indeterminado")]
    [InlineData("policy stopped batch", "Omitido")]
    public Task SystemicOrUncertainResultStopsBatchAndCannotBeRetriedOnSameScan(string scenario, string firstStatus) => OnSta(async () =>
    {
        using var fixture = new Fixture("a.tmp", "b.tmp");
        var op = new Operation
        {
            Execute = (_, _, _, admission) => Task.FromResult(scenario switch
            {
                "unsupported success" => new(CleanupFileState.Completed, "Sin pasar por la admisión."),
                "policy stopped batch" => new(CleanupFileState.Skipped, "Las reglas cambiaron.", StopBatch: true),
                _ => ResultAfterCommit(admission, new(CleanupFileState.Uncertain, "Sin recibo."))
            })
        };
        using var view = fixture.CreateView(op, presenter: _ => true);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        await ClickAsync(Find<Button>(view, "InspectionRecycle"));
        var report = Assert.IsType<CleanupBatchReport>(model.LastCleanup);
        Assert.Equal(new[] { firstStatus, "No procesado" }, report.Entries.Select(entry => entry.Status));
        if (scenario == "policy stopped batch")
            Assert.Contains("reglas cambiaron", report.Entries[1].Reason);
        else
            Assert.Contains("No se reintentó.", report.Guidance);
        Assert.Equal(2, model.SelectionCount);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        await model.RecycleCommand.ExecuteAsync(null);
        Assert.Single(op.Calls);
        fixture.AssertIntact();
    });

    [Fact]
    public Task NotProcessedWithoutStopFlagPreservesTheRemainingSelection() => OnSta(async () =>
    {
        using var fixture = new Fixture("a.tmp", "b.tmp");
        const string reason = "No se pudo iniciar la operación.";
        var op = new Operation
        {
            Execute = (index, _, _, admission) => index == 0
                ? Task.FromResult(new CleanupFileResult(CleanupFileState.NotProcessed, reason))
                : Complete(admission)
        };
        using var view = fixture.CreateView(op, presenter: _ => true);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.ScanAsync(model);
        model.SelectVisibleCommand.Execute(null);
        var expected = model.ActionRows.Select(row => row.Observation.Original!.FullPath).ToArray();

        await ClickAsync(Find<Button>(view, "InspectionRecycle"));

        var report = Assert.IsType<CleanupBatchReport>(model.LastCleanup);
        Assert.Equal(2, expected.Length);
        Assert.Single(op.Calls);
        Assert.Equal(expected, report.Entries.Select(entry => entry.FullPath));
        Assert.All(report.Entries, entry => Assert.Equal(CleanupFileState.NotProcessed, entry.Result.State));
        Assert.Equal(reason, report.Entries[0].Reason);
        Assert.Contains(reason, report.Entries[1].Reason);
        Assert.Equal(2, model.SelectionCount);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        await model.RecycleCommand.ExecuteAsync(null);
        Assert.Single(op.Calls);
        fixture.AssertIntact();
    });

    private static Task<CleanupFileResult> Complete(CleanupItemAdmission admission) =>
        Task.FromResult(ResultAfterCommit(admission, new(CleanupFileState.Completed, "Confirmado por la prueba.")));

    private static CleanupFileResult ResultAfterCommit(CleanupItemAdmission admission, CleanupFileResult result, Action? commit = null) =>
        admission.TryCommit(commit ?? (static () => { })) ? result
            : new(CleanupFileState.NotProcessed, "La autorización de este archivo ya no está disponible.");

    private static Task ClickAsync(Button button)
    {
        Assert.True(button.IsEnabled);
        return Assert.IsType<CommunityToolkit.Mvvm.Input.AsyncRelayCommand>(button.Command).ExecuteAsync(null);
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject current)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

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

    private sealed class Operation : IManualCleanupOperation
    {
        internal string? Refuse { get; init; }
        internal List<CleanItem> Calls { get; } = [];
        internal Func<int, ManualScanPlan, CleanItem, CleanupItemAdmission, Task<CleanupFileResult>>? Execute { get; set; }
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => Refuse;
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            (Execute ?? Unexpected)(Add(item), plan, item, admission);

        private static Task<CleanupFileResult> Unexpected(int index, ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            throw new InvalidOperationException("No operation expected.");

        private int Add(CleanItem item)
        {
            Calls.Add(item);
            return Calls.Count - 1;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
                ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."),
            $"manual-cleanup-{Guid.NewGuid():N}");
        internal string Scope { get; }
        private readonly string[] files;
        private readonly WindowsScanner scanner;
        internal InspectionPreferences Preferences { get; }

        internal Fixture(params string[] names)
        {
            var temp = Path.Combine(root, "temp");
            Scope = Directory.CreateDirectory(Path.Combine(temp, "selected")).FullName;
            files = (names.Length == 0 ? ["stale.tmp"] : names).Select(name => Path.Combine(Scope, name)).ToArray();
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "Synthetic manual cleanup fixture.");
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
            }
            WriteSettings();
            scanner = new(new ScanProtectionContext(temp, [], Path.Combine(root, "settings.json")));
            var store = new DetectionCatalogStore(root);
            Preferences = new(() => store);
            Preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        }

        internal InspectionView CreateView(IManualCleanupOperation? recycle = null, IManualCleanupOperation? delete = null,
            Func<CleanupReviewBinding, bool>? presenter = null)
        {
            var view = new InspectionView(scanner, recycle, delete, presenter);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(Preferences);
            Preferences.Changed += model.OnPreferencesChanged;
            return view;
        }

        internal void WriteSettings(bool disabled = false) => File.WriteAllText(Path.Combine(root, "settings.json"),
            disabled ? """{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}"""
                : """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");

        internal async Task ScanAsync(InspectionViewModel model)
        {
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([Scope]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.True(model.AnalyzeCommand.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(files.Order(), model.VisibleRows.Select(row => row.FullPath).Order());
        }

        internal void AssertIntact() => Assert.All(files, file => Assert.Equal("Synthetic manual cleanup fixture.", File.ReadAllText(file)));

        public void Dispose()
        {
            foreach (var file in files)
            {
                File.Delete(file);
                var leaf = Path.GetDirectoryName(file)!;
                while (leaf != Scope && Directory.Exists(leaf) && !Directory.EnumerateFileSystemEntries(leaf).Any())
                {
                    Directory.Delete(leaf);
                    leaf = Path.GetDirectoryName(leaf)!;
                }
            }
            File.Delete(Path.Combine(root, "detection-catalog.lock"));
            File.Delete(Path.Combine(root, "settings.json"));
            Directory.Delete(Scope);
            Directory.Delete(Path.GetDirectoryName(Scope)!);
            Directory.Delete(root);
        }
    }

    private sealed class UnshownDialog : IDisposable
    {
        private readonly CleanupConfirmationDialog dialog;

        internal UnshownDialog(CleanupReviewBinding binding, out CleanupConfirmationDialog dialog)
        {
            this.dialog = dialog = new CleanupConfirmationDialog(binding);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }

        public void Dispose() => dialog.Close();
    }
}

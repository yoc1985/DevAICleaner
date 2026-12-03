using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Tests.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Closeout;

[CollectionDefinition("Closeout WPF", DisableParallelization = true)]
public sealed class CloseoutWpfCollection { }

[Collection("Closeout WPF")]
public sealed class PreferenceWorkflowTests
{
    [Fact]
    public Task ComposedWindowRequiresExplicitLoadPrepareAndSimulationOfRealFixture() => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        var temp = Directory.CreateDirectory(Path.Combine(fixture.Root, "safe-temp")).FullName;
        var path = Path.Combine(temp, "old.tmp");
        File.WriteAllText(path, "synthetic");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var storeOpens = 0;
        var window = new MainWindow(new WindowsScanner(new ScanProtectionContext(temp, [])), () =>
        {
            Interlocked.Increment(ref storeOpens);
            return fixture.Store;
        });
        try
        {
            var tabs = Assert.IsType<TabControl>(window.Content);
            var editor = Assert.Single(tabs.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<RuleEditorView>());
            var view = Assert.Single(tabs.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<InspectionView>());
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.Mode = CleanMode.General;
            model.AddRoots([temp]);
            Assert.False(model.PrepareScopeCommand.CanExecute(null));
            Assert.Equal(0, storeOpens);
            await editor.RefreshAsync();
            Assert.Equal(1, storeOpens);
            Assert.Empty(model.EffectiveScope);
            Assert.Empty(model.VisibleRows);
            Assert.False(model.IsScanning);
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Equal(temp, Assert.Single(model.EffectiveScope));
            Assert.Empty(model.VisibleRows);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(path, Assert.Single(model.VisibleRows).FullPath);
            Assert.False(model.SimulateCommand.CanExecute(null));
            model.SelectVisibleCommand.Execute(null);
            await model.SimulateCommand.ExecuteAsync(null);
            Assert.Equal(1, Assert.IsType<SimulationPreview>(model.Preview).CurrentCount);
            Assert.Equal("synthetic", File.ReadAllText(path));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NoOpKeepsHiddenMarksAndSimulationButEffectiveSaveDiscardsBoth() => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        var scanner = new Scanner();
        using var model = new InspectionViewModel(scanner, new Paths());
        var gate = new InspectionPreferences(() => fixture.Store);
        var editor = new RuleEditorModel(() => fixture.Store);
        editor.PreferencesChanged += (_, args) => gate.Update(args);
        model.BindPreferences(gate);
        gate.Changed += model.OnPreferencesChanged;
        model.AddRoots([fixture.Root]);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(0, scanner.Calls);
        await editor.RefreshAsync();
        Assert.Equal(0, scanner.Calls);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(0, model.SelectionCount);
        model.SelectVisibleCommand.Execute(null);
        model.Search = "first.tmp";
        Assert.Equal(1, model.HiddenSelectionCount);
        Assert.Equal(2, model.ActionRows.Length);
        Assert.All(model.ActionRows, item =>
        {
            Assert.Contains("traslado seguro", item.RecyclingText);
            Assert.Contains("borrado seguro", item.PermanentDeleteText);
        });
        await model.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(model.Preview);
        Assert.Equal(2, preview.Entries.Length);
        Assert.Equal(1, preview.HiddenAtStart);
        Assert.Equal(1, preview.ExcludedCount);

        var revision = gate.Snapshot;
        await editor.SaveAsync();
        Assert.Same(revision, gate.Snapshot);
        Assert.Same(preview, model.Preview);
        editor.Rows[0].Enabled = false;
        Assert.Same(preview, model.Preview);
        await editor.SaveAsync();
        Assert.False(revision!.IsSameRevision(gate.Snapshot));
        Assert.Empty(model.ActionRows);
        Assert.Empty(model.VisibleRows);
        Assert.Equal(0, model.HiddenSelectionCount);
        Assert.Null(model.Preview);
        Assert.False(model.SimulateCommand.CanExecute(null));
        Assert.Equal(1, scanner.Calls);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(2, scanner.Calls);
        Assert.Equal(0, model.SelectionCount);
    });

    [Fact]
    public Task BadReadAndConflictedSaveCannotRunScanAndKeepLastValidEditorDisplay() => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        var scanner = new Scanner();
        using var model = new InspectionViewModel(scanner, new Paths());
        var editor = new RuleEditorModel(() => fixture.Store);
        var gate = new InspectionPreferences(() => fixture.Store);
        editor.PreferencesChanged += (_, args) => gate.Update(args);
        model.BindPreferences(gate);
        gate.Changed += model.OnPreferencesChanged;
        model.AddRoots([fixture.Root]);
        await editor.RefreshAsync();
        var previous = Assert.IsType<CatalogSnapshot>(editor.LastValidSnapshot);
        var accepted = fixture.Store.Save(previous, previous.Catalog.WithRules([]));
        Assert.Equal(CatalogStatus.Ready, accepted.Status);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(0, scanner.Calls);
        Assert.Null(gate.Snapshot);

        editor.Rows[0].Enabled = false;
        await editor.SaveAsync();
        Assert.Same(previous, editor.LastValidSnapshot);
        Assert.Null(gate.Snapshot);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        await editor.RefreshAsync();
        Assert.True(accepted.Snapshot!.IsSameRevision(gate.Snapshot));

        File.WriteAllText(fixture.Sidecar, "{invalid");
        await editor.RefreshAsync();
        Assert.True(accepted.Snapshot.IsSameRevision(editor.LastValidSnapshot));
        Assert.Null(gate.Snapshot);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        Assert.Equal(0, scanner.Calls);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LateSuccessfulGuardCannotAdmitWorkAfterNewEventOrClose(bool close) => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = fixture.Read();
        var gate = new InspectionPreferences(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException();
            return fixture.Store;
        });
        gate.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, snapshot));
        var old = gate.CheckAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (close)
                gate.Close();
            else
                gate.Update(new(RuleEditorChange.Checking, null, snapshot, null));
        }
        finally { release.Set(); }
        Assert.False(await old);
        Assert.Null(gate.Snapshot);
    });

    [Fact]
    public Task ExplicitCopyChecksRevisionEvenWhileOldRowIsStillFocused() => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        var scanner = new Scanner();
        var paths = new Paths();
        using var model = new InspectionViewModel(scanner, paths);
        var gate = new InspectionPreferences(() => fixture.Store);
        await AnalyzeWithPreferences(model, gate, fixture);
        model.FocusedRow = model.VisibleRows[0];
        var path = model.FocusedRow.FullPath;
        Assert.Empty(paths.Copied);
        model.CopyFocusedCommand.Execute(null);
        await CopySettled(model);
        Assert.Equal(path, Assert.Single(paths.Copied));
        var old = fixture.Read();
        Assert.Equal(CatalogStatus.Ready, fixture.Store.Save(old, old.Catalog.WithRules([])).Status);
        model.CopyFocusedCommand.Execute(null);
        await CopySettled(model);
        Assert.Equal(path, Assert.Single(paths.Copied));
        Assert.Null(model.FocusedRow);
        Assert.Null(gate.Snapshot);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PendingCopyCannotPublishAfterFocusOrPreferenceTransition(bool changeFocus) => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        using var delay = new DelayedRead(fixture);
        var paths = new Paths();
        using var model = new InspectionViewModel(new Scanner(), paths);
        var gate = new InspectionPreferences(delay.Open);
        await AnalyzeWithPreferences(model, gate, fixture);
        model.FocusedRow = model.VisibleRows[0];
        delay.Block = true;
        model.CopyFocusedCommand.Execute(null);
        try
        {
            await delay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (changeFocus)
            {
                var original = model.FocusedRow;
                model.FocusedRow = model.VisibleRows[1];
                model.FocusedRow = original;
            }
            else
                gate.Update(new(RuleEditorChange.Checking, null, gate.Snapshot, null));
        }
        finally { delay.Release.Set(); }
        await CopySettled(model);
        Assert.Empty(paths.Copied);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellingBeforeNativeScanSettlesOnlyTheCurrentGeneration(bool invalidate) => OnSta(async () =>
    {
        using var fixture = new RuleEditorTests.Fixture();
        using var delay = new DelayedRead(fixture) { Block = true };
        var scanner = new Scanner();
        using var model = new InspectionViewModel(scanner, new Paths());
        var gate = new InspectionPreferences(delay.Open);
        Admit(model, gate, fixture);
        var pending = model.AnalyzeCommand.ExecuteAsync(null);
        string? recovery = null;
        try
        {
            await delay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.CancelScanCommand.CanExecute(null));
            model.CancelScanCommand.Execute(null);
            if (invalidate)
            {
                gate.Update(new(RuleEditorChange.Checking, null, gate.Snapshot, null));
                recovery = model.StatusText;
                Assert.Contains("Cargue las preferencias", recovery);
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(model.IsScanning);
            Assert.Equal(0, scanner.Calls);
            Assert.Equal(invalidate ? recovery : "Análisis cancelado.", model.StatusText);
            if (invalidate)
                Assert.Empty(model.Omissions);
            else
                Assert.Equal(new ScanOmission(SkipReason.Cancelled, 1), Assert.Single(model.Omissions));
        }
        finally { delay.Release.Set(); }
    });

    private static async Task AnalyzeWithPreferences(InspectionViewModel model, InspectionPreferences gate,
        RuleEditorTests.Fixture fixture)
    {
        Admit(model, gate, fixture);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(2, model.VisibleRows.Length);
    }

    private static void Admit(InspectionViewModel model, InspectionPreferences gate, RuleEditorTests.Fixture fixture)
    {
        gate.Changed += model.OnPreferencesChanged;
        model.BindPreferences(gate);
        model.AddRoots([fixture.Root]);
        gate.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, fixture.Read()));
    }

    private static Task CopySettled(InspectionViewModel model) =>
        Assert.IsAssignableFrom<Task>(model.CopyFocusedCommand.ExecutionTask);

    private sealed class DelayedRead(RuleEditorTests.Fixture fixture) : IDisposable
    {
        internal volatile bool Block;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        private readonly ManualResetEventSlim exited = new();

        internal DetectionCatalogStore Open()
        {
            if (Block)
            {
                Entered.TrySetResult();
                try
                {
                    if (!Release.Wait(TimeSpan.FromSeconds(6)))
                        throw new TimeoutException();
                }
                finally { exited.Set(); }
            }
            return fixture.Store;
        }

        public void Dispose()
        {
            Release.Set();
            if (Entered.Task.IsCompleted)
                Assert.True(exited.Wait(TimeSpan.FromSeconds(6)));
            Release.Dispose();
            exited.Dispose();
        }
    }

    [Fact]
    public Task DestructiveChoicesHaveNoCommandAndInspectionReasonIsPreserved() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        foreach (var id in new[] { "InspectionRecycleUnavailable", "InspectionPermanentDeleteUnavailable" })
        {
            var button = Assert.Single(Descendants(view).OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == id);
            Assert.False(button.IsEnabled);
            Assert.Null(button.Command);
            Assert.NotEmpty(AutomationProperties.GetHelpText(button));
        }
        var row = new InspectionRow(Item("custom.tmp") with
        {
            Kind = CandidateKind.InspectionOnly, InspectionReason = SkipReason.CustomRuleInspection
        }, true);
        Assert.False(row.CanMark);
        Assert.Contains(row.Reason, row.RecyclingText);
        Assert.Contains(row.Reason, row.PermanentDeleteText);
        return Task.CompletedTask;
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent) =>
        LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

    private static InspectionObservation Item(string name) =>
        new(@"Q:\Fixture\" + name, "user_temp_files", "userTemp", RiskLevel.Low,
            CandidateKind.StaleUserTemporaryFile, default, 3, DateTimeOffset.UtcNow.AddDays(-3), null, false);

    private sealed class Scanner : IInspectionScanner
    {
        internal int Calls;
        public Task<InspectionResult> ScanAsync(ScanRequest request, CancellationToken token, IProgress<ScanProgress> progress)
        {
            Calls++;
            return Task.FromResult(new InspectionResult(ScanStatus.Complete, [Item("first.tmp"), Item("second.tmp")],
                ImmutableDictionary<SkipReason, int>.Empty, default));
        }
        public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, InspectionObservation observation,
            CancellationToken token) => Task.FromResult(observation.FullPath.EndsWith("second.tmp", StringComparison.Ordinal)
                ? new ScanRevalidation(false, SkipReason.SnapshotChanged) : new ScanRevalidation(true, null));
    }

    private sealed class Paths : IInspectionPathActions
    {
        internal List<string> Copied { get; } = [];
        public void Copy(string path) => Copied.Add(path);
        public void OpenFolder(string folder) => throw new InvalidOperationException();
    }

    private static async Task OnSta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await action(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}

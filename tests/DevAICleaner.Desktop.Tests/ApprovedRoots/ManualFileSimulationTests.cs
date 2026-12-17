using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

[Collection("Closeout WPF")]
public sealed partial class ManualFileSimulationTests
{
    [Fact]
    public Task ManualMarksAndResultsAreReachableInTheViewWithoutChangingScanSelection() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var first = fixture.File("first.txt", "abc");
        var second = fixture.File(new string('b', 162) + "_tail__B29.txt", "long fixture");
        var choices = new Queue<string>([first, second]);
        var forbidden = new ForbiddenActions();
        using var view = new InspectionView(fixture.Scanner, forbidden, forbidden, forbidden.Confirm, (_, _) => choices.Dequeue());
        var window = new Window { Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var vm = Assert.IsType<InspectionViewModel>(view.DataContext);
            using var saved = await fixture.OpenOffer(vm);
            await Pick(vm, 2);
            var list = Assert.IsType<ListBox>(view.FindName("ManualFilesList"));
            list.SelectedIndex = 0;
            var simulate = Assert.IsType<Button>(view.FindName("SimulateManualFiles"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(simulate.IsEnabled);
            var firstMark = MarkControl(list, 0);
            var secondMark = MarkControl(list, 1);
            Assert.False(firstMark.IsChecked);
            Assert.False(secondMark.IsChecked);
            Assert.True(secondMark.IsTabStop);
            var peer = Assert.IsAssignableFrom<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(secondMark));
            var expectedName = $"Incluir en la simulación manual: {second}";
            Assert.Equal(second, Assert.IsType<string>(secondMark.Content));
            Assert.Equal(expectedName, AutomationProperties.GetName(secondMark));
            Assert.Equal(expectedName, peer.GetName());
            Assert.Equal(second, Assert.Single(VisualChildren<TextBlock>(secondMark)).Text);
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            Assert.True(secondMark.IsChecked);
            Assert.False(firstMark.IsChecked);
            Assert.True(simulate.IsEnabled);
            AssertReachable(simulate, view);
            Assert.False(vm.SimulateCommand.CanExecute(null));
            Assert.False(vm.RecycleCommand!.CanExecute(null));
            Assert.False(vm.PermanentDeleteCommand!.CanExecute(null));
            await Assert.IsAssignableFrom<IAsyncRelayCommand>(simulate.Command).ExecuteAsync(null);

            var grid = Assert.IsType<DataGrid>(view.FindName("ManualSimulationResults"));
            var entry = Assert.IsType<SimulationEntry>(Assert.Single(grid.Items.Cast<object>()));
            Assert.Equal(second, entry.FullPath);
            Assert.Equal("Coincide con la observación", entry.Outcome);
            Assert.Equal(12, entry.EstimatedBytes);
            Assert.True(entry.WasChecked);
            grid.SelectedIndex = 0;
            var path = Assert.IsType<TextBox>(view.FindName("ManualSimulationPath"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(path.IsReadOnly);
            Assert.Equal(second, path.Text);
            AssertReachable(path, view);
            toggle.Toggle();
            Assert.False(secondMark.IsChecked);
            Assert.False(simulate.IsEnabled);
            Assert.Empty(grid.Items.Cast<object>());
            Assert.Empty(vm.ActionRows);
            Assert.Null(vm.Preview);
            Assert.Equal("abc", File.ReadAllText(first));
            Assert.Equal("long fixture", File.ReadAllText(second));
            Assert.Equal(0, forbidden.Calls);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task FrozenListOrderReportsMismatchAndContinuesPastAnIndependentRefusal() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var changed = fixture.File("changed.txt");
        var replaced = fixture.File("replaced.txt");
        var removed = fixture.File("missing.txt");
        var unchanged = fixture.File("current.txt", "payload");
        using var vm = fixture.Model(changed, replaced, removed, unchanged);
        using var saved = await fixture.OpenOffer(vm);
        await Pick(vm, 4);
        foreach (var row in vm.ManualFiles.Rows.Reverse())
            Mark(vm, row);
        File.AppendAllText(changed, "-externally changed");
        File.Move(replaced, replaced + ".original");
        fixture.File("replaced.txt");
        File.Move(removed, removed + ".moved");

        await Simulate(vm);
        var result = Report(vm);
        Assert.True(result.FullyChecked);
        Assert.Collection(result.Entries,
            entry => Check(entry, changed, SkipReason.SnapshotChanged, true),
            entry => Check(entry, replaced, SkipReason.SnapshotChanged, true),
            entry => Check(entry, removed, SkipReason.ObjectUnavailable, true),
            entry => Check(entry, unchanged, null, true));
        Assert.Equal(7, result.Entries[3].EstimatedBytes);
        Assert.Null(vm.Preview);
        Assert.Empty(vm.ActionRows);
        Assert.Equal("fixture-externally changed", File.ReadAllText(changed));
        Assert.Equal("fixture", File.ReadAllText(replaced));
        Assert.Equal("fixture", File.ReadAllText(replaced + ".original"));
        Assert.Equal("fixture", File.ReadAllText(removed + ".moved"));
        Assert.Equal("payload", File.ReadAllText(unchanged));
        Assert.Equal(0, fixture.Actions.Calls);
    });

    [Fact]
    public Task NewLocalGitEvidenceIsARefusalNotARefreshedMark() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var file = fixture.File("first.txt");
        using var vm = fixture.Model(file);
        using var saved = await fixture.OpenOffer(vm);
        await Pick(vm, 1);
        var row = Assert.Single(vm.ManualFiles.Rows);
        Mark(vm, row);
        fixture.File(".git", "gitdir: never-follow");
        await Simulate(vm);
        var entry = Assert.Single(Report(vm).Entries);
        Check(entry, file, SkipReason.GitMetadata, true);
        Assert.Contains("Git", entry.Outcome);
        Assert.Same(row, Assert.Single(vm.ManualFiles.Rows));
        Assert.Equal(0, fixture.Actions.Calls);
    });

    [Fact]
    public Task RemovedApprovalMakesTheCurrentTargetAndTailUnchecked() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var vm = fixture.Model(fixture.File("first.txt"), fixture.File("second.txt"));
        using var saved = await fixture.OpenOffer(vm);
        await PickAndMark(vm);
        var registry = fixture.Registry();
        var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
        Assert.Equal(ApprovedRootStatus.Ready, registry.Revoke(snapshot, Assert.Single(snapshot.Rows), ScanSettings.Default).Status);
        fixture.Checkpoint = () => throw new InvalidOperationException("No file should reach the final check.");
        await Simulate(vm);
        AssertUnchecked(vm, SkipReason.InvalidRoot);
    });

    [Fact]
    public Task BusyNativeReadStopsTheBatchWithoutRetry() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var paths = new[] { fixture.File("first.txt"), fixture.File("second.txt") };
        using var vm = fixture.Model(paths);
        using var saved = await fixture.OpenOffer(vm);
        await PickAndMark(vm);
        await WithPendingSimulation(fixture, vm, async () =>
        {
            Cancel(vm);
            await Simulate(vm); // Windows' single read remains occupied by the canceled caller.
            AssertUnchecked(vm, SkipReason.ScanBusy);
        });
        AssertUnchecked(vm, SkipReason.ScanBusy);
    });

    [Fact]
    public Task WholeBatchDeadlineKeepsCompletedChecksAndDoesNotReadTheTail() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var paths = new[] { fixture.File("first.txt"), fixture.File("second.txt"), fixture.File("third.txt") };
        var clock = new BatchClock();
        using var vm = fixture.Model(clock, paths);
        using var saved = await fixture.OpenOffer(vm);
        await PickAndMark(vm, paths.Length);

        await WithPendingSimulation(fixture, vm, () =>
        {
            clock.Expire();
            return Task.CompletedTask;
        }, pauseOn: 2);

        var report = Report(vm);
        Assert.False(report.FullyChecked);
        Assert.Collection(report.Entries,
            entry => Check(entry, paths[0], null, true),
            entry => Check(entry, paths[1], SkipReason.ElapsedLimit, false),
            entry => Check(entry, paths[2], SkipReason.ElapsedLimit, false));
        Assert.Equal(0, fixture.Actions.Calls);
    });

    [Theory]
    [InlineData("unmark")]
    [InlineData("remove")]
    [InlineData("clear")]
    [InlineData("revoke")]
    [InlineData("preferences")]
    [InlineData("detach")]
    public Task EditsAndRevocationDiscardInFlightResultsAndDoNotReviveStaleRows(string edit) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var vm = fixture.Model(fixture.File("first.txt"), fixture.File("second.txt"));
        var preferences = fixture.BindPreferences(vm);
        using var saved = await fixture.OpenOffer(vm);
        await PickAndMark(vm);
        var first = vm.ManualFiles.Rows[0];
        await WithPendingSimulation(fixture, vm, async () =>
        {
            Assert.False(vm.PickManualFileCommand.CanExecute(null));
            Assert.True(vm.CancelManualSimulationCommand.CanExecute(null));
            switch (edit)
            {
                case "unmark": Mark(vm, first); break;
                case "remove": vm.RemoveManualFileCommand.Execute(first); break;
                case "clear": vm.ClearManualFilesCommand.Execute(null); break;
                case "revoke": await saved.RevokeCommand.ExecuteAsync(null); break;
                case "preferences": fixture.ChangePreferences(preferences); break;
                case "detach": vm.SetManualFileViewAttached(false); break;
                default: throw new ArgumentOutOfRangeException(nameof(edit));
            }
            Assert.False(vm.CancelManualSimulationCommand.CanExecute(null));
            Assert.Null(vm.ManualFiles.Preview);
        });
        Assert.Null(vm.ManualFiles.Preview);
        if (edit == "unmark")
        {
            await Simulate(vm);
            Assert.Equal(vm.ManualFiles.Rows[1].FullPath, Assert.Single(Report(vm).Entries).FullPath);
        }
        else
        {
            Assert.False(first.IsMarked);
            first.IsMarked = true;
            Assert.False(first.IsMarked);
            Assert.Equal(edit == "remove", vm.SimulateManualFilesCommand.CanExecute(null));
        }
    });

    [Fact]
    public Task GeneralTempSimulationStillUsesOnlyScanMarks() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var vm = fixture.Model();
        var path = Path.Combine(fixture.Temp, "ordinary.tmp");
        File.WriteAllText(path, "preserved");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-14));
        vm.Mode = CleanMode.General;
        Assert.True(vm.AddRoots([fixture.Temp]));
        await ReviewAndAnalyze(vm);
        vm.SelectVisibleCommand.Execute(null);
        Assert.Equal(path, Assert.Single(vm.ActionRows).FullPath);
        Assert.False(vm.SimulateManualFilesCommand.CanExecute(null));
        await vm.SimulateCommand.ExecuteAsync(null);
        var entry = Assert.Single(Assert.IsType<SimulationPreview>(vm.Preview).Entries);
        Check(entry, path, null, true);
        Assert.Null(vm.ManualFiles.Preview);
        Assert.Equal("preserved", File.ReadAllText(path));
        Assert.Equal(0, fixture.Actions.Calls);
    });

    private static CheckBox MarkControl(ListBox list, int index)
    {
        list.ScrollIntoView(list.Items[index]);
        list.UpdateLayout();
        return Assert.Single(VisualChildren<CheckBox>((DependencyObject)list.ItemContainerGenerator.ContainerFromIndex(index)));
    }

    private static IEnumerable<T> VisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
                yield return match;
            foreach (var descendant in VisualChildren<T>(child))
                yield return descendant;
        }
    }

    private static void AssertReachable(FrameworkElement element, InspectionView view)
    {
        element.BringIntoView();
        view.UpdateLayout();
        var outer = Assert.Single(VisualChildren<ScrollViewer>(view),
            scroll => System.Windows.Automation.AutomationProperties.GetAutomationId(scroll) == "InspectionControls");
        var viewport = Assert.IsType<ScrollContentPresenter>(
            outer.Template.FindName("PART_ScrollContentPresenter", outer));
        var bounds = element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Height > 0 && bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1,
            $"Expected the control at {bounds} within the {viewport.ActualHeight} DIP viewport.");
    }

    private static async Task Pick(InspectionViewModel vm, int count)
    {
        for (var index = 0; index < count; index++)
        {
            Assert.True(vm.PickManualFileCommand.CanExecute(null));
            await vm.PickManualFileCommand.ExecuteAsync(null);
        }
        Assert.Equal(count, vm.ManualFiles.Rows.Length);
    }

    private static async Task PickAndMark(InspectionViewModel vm, int count = 2)
    {
        await Pick(vm, count);
        foreach (var row in vm.ManualFiles.Rows)
            Mark(vm, row);
    }

    private static ManualSimulationPreview Report(InspectionViewModel vm) =>
        Assert.IsType<ManualSimulationPreview>(vm.ManualFiles.Preview);

    private static void Mark(InspectionViewModel vm, ManualFileRow row)
    {
        Assert.True(vm.CanEditManualFiles);
        var marked = !row.IsMarked;
        row.IsMarked = marked;
        Assert.Equal(marked, row.IsMarked);
    }

    private static Task Simulate(InspectionViewModel vm)
    {
        Assert.True(vm.SimulateManualFilesCommand.CanExecute(null));
        return vm.SimulateManualFilesCommand.ExecuteAsync(null);
    }

    private static void Cancel(InspectionViewModel vm)
    {
        Assert.True(vm.CancelManualSimulationCommand.CanExecute(null));
        vm.CancelManualSimulationCommand.Execute(null);
    }

    private static void Check(SimulationEntry entry, string path, SkipReason? reason, bool wasChecked)
    {
        Assert.Equal(path, entry.FullPath);
        Assert.Equal(reason, entry.Exclusion);
        Assert.Equal(wasChecked, entry.WasChecked);
        if (reason is not null)
        {
            Assert.StartsWith(wasChecked ? "Excluido:" : "Sin comprobar:", entry.Outcome);
            Assert.Equal(0, entry.EstimatedBytes);
        }
    }

    private static void AssertUnchecked(InspectionViewModel vm, SkipReason reason)
    {
        var report = Report(vm);
        Assert.False(report.FullyChecked);
        Assert.Collection(report.Entries,
            item => Check(item, vm.ManualFiles.Rows[0].FullPath, reason, false),
            item => Check(item, vm.ManualFiles.Rows[1].FullPath, reason, false));
    }

    private static async Task WithPendingSimulation(Fixture fixture, InspectionViewModel vm, Func<Task> test, int pauseOn = 1)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var reads = 0;
        fixture.Checkpoint = () =>
        {
            if (Interlocked.Increment(ref reads) != pauseOn)
                return;
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release its native read.");
        };
        var run = Simulate(vm);
        Task? nativeRead = null;
        try
        {
            var first = await Task.WhenAny(reached.Task, run).WaitAsync(TimeSpan.FromSeconds(5));
            if (first == run)
                await run;
            Assert.Same(reached.Task, first);
            nativeRead = fixture.ActiveRead;
            await test();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            if (nativeRead is not null)
                await nativeRead.WaitAsync(TimeSpan.FromSeconds(5));
            await run;
            fixture.Checkpoint = null;
        }
        Assert.Equal(pauseOn, reads);
    }

    private static async Task ReviewAndAnalyze(InspectionViewModel vm)
    {
        Assert.True(vm.PrepareScopeCommand.CanExecute(null));
        await vm.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(vm.AnalyzeCommand.CanExecute(null));
        await vm.AnalyzeCommand.ExecuteAsync(null);
    }

    private static async Task OnSta(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await test(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string root = Path.Combine(Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."), $"manual-sim-{Guid.NewGuid():N}");
        private string Settings => Path.Combine(root, "DevAICleaner");
        internal string Temp => Path.Combine(root, "Temp");
        private string Folder => Path.Combine(root, "Workspace");
        private readonly ScanProtectionContext protection;
        internal WindowsScanner Scanner { get; }
        internal ForbiddenActions Actions { get; } = new();
        internal Action? Checkpoint
        {
            set => typeof(WindowsScanner).GetProperty("BeforeManualFileFinalChecks", Internal)!.SetValue(Scanner, value);
        }
        internal Task ActiveRead => Assert.IsAssignableFrom<Task>(
            typeof(WindowsScanner).GetProperty("ActiveRead", Internal)!.GetValue(Scanner));

        internal Fixture()
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Temp);
            Directory.CreateDirectory(Folder);
            protection = new(Temp, [Settings], Path.Combine(Settings, "settings.json"));
            Scanner = new(protection);
            var registry = Registry();
            var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(snapshot, Folder, ScanSettings.Default).Status);
        }

        internal ApprovedRootRegistry Registry() => new(Settings, protection);

        internal InspectionPreferences BindPreferences(InspectionViewModel vm, Func<DetectionCatalogStore>? createStore = null)
        {
            var store = PreferenceStore();
            var preferences = new InspectionPreferences(createStore ?? (() => store));
            var current = store.Open();
            preferences.Update(new(RuleEditorChange.Refreshed, current.Status, null, current.Snapshot));
            vm.BindPreferences(preferences);
            preferences.Changed += vm.OnPreferencesChanged;
            return preferences;
        }

        internal DetectionCatalogStore PreferenceStore() => new(Settings);

        internal void ProtectFolderOnDisk(CatalogSnapshot expected)
        {
            var store = PreferenceStore();
            var edit = store.Save(expected, expected.Catalog.WithAdditionalProtectedPaths([Folder]));
            Assert.Equal(CatalogStatus.Ready, edit.Status);
            var reopened = Assert.IsType<CatalogSnapshot>(PreferenceStore().Open().Snapshot);
            Assert.False(expected.IsSameRevision(reopened));
            Assert.Contains(Folder, reopened.Catalog.AdditionalProtectedPaths);
        }

        internal void ChangePreferences(InspectionPreferences preferences)
        {
            var store = new DetectionCatalogStore(Settings);
            var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            var next = store.Save(current, current.Catalog.WithAdditionalProtectedPaths([Folder]));
            Assert.NotNull(next.Snapshot);
            preferences.Update(new(RuleEditorChange.Saved, next.Status, current, next.Snapshot));
        }

        internal string File(string name, string content = "fixture")
        {
            var path = Path.Combine(Folder, name);
            System.IO.File.WriteAllText(path, content);
            return path;
        }

        internal InspectionViewModel Model(params string[] choices) => Model(TimeProvider.System, choices);

        internal InspectionViewModel Model(TimeProvider clock, params string[] choices)
        {
            var queue = new Queue<string>(choices);
            var vm = new InspectionViewModel(new InspectionScanner(Scanner), Actions, clock, manualScanner: Scanner,
                recycle: Actions, permanentDelete: Actions, presentCleanup: Actions.Confirm, pickManualFile: _ => queue.Dequeue());
            vm.SetManualFileViewAttached(true);
            return vm;
        }

        internal async Task<ApprovedRootsViewModel> OpenOffer(InspectionViewModel vm)
        {
            var saved = new ApprovedRootsViewModel(Registry, vm, () => null, () => true, () => { });
            await saved.RefreshCommand.ExecuteAsync(null);
            saved.SelectedRow = Assert.Single(saved.Rows);
            Assert.True(saved.UseCommand.CanExecute(null));
            await saved.UseCommand.ExecuteAsync(null);
            await ReviewAndAnalyze(vm);
            Assert.True(vm.ManualFiles.Available);
            return saved;
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    private sealed class BatchClock : TimeProvider
    {
        private Action? expire;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Null(expire);
            Assert.Equal(TimeSpan.FromSeconds(5), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            expire = () => callback(state);
            return new OneShot(this);
        }

        internal void Expire() => Assert.IsType<Action>(expire)();

        private sealed class OneShot(BatchClock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => clock.expire = null;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ForbiddenActions : IInspectionPathActions, IManualCleanupOperation
    {
        internal int Calls { get; private set; }
        internal bool Confirm(CleanupReviewBinding _) => Unexpected<bool>();
        public void Copy(string path) => Unexpected<bool>();
        public void OpenFolder(string folder) => Unexpected<bool>();
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => Unexpected<string>();
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            Unexpected<Task<CleanupFileResult>>();

        private T Unexpected<T>()
        {
            ++Calls;
            throw new InvalidOperationException("Simulation must never call Shell or cleanup.");
        }
    }
}

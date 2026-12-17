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
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Cleanup;

[Collection("Closeout WPF")]
public sealed class GeneralResultToggleTests
{
    private const string RowMarkId = "InspectionResultMark";
    private static readonly Rect Viewport = new(0, 0, 1158, 723);

    [Fact]
    public Task RowButtonMarksBWithAFocusedAndBothReviewsKeepTheHiddenOriginal() => WithGeneral(async (f, view, model) =>
    {
        var a = Row(model, f.A);
        var b = Row(model, f.B);
        var original = Assert.IsType<CleanItem>(b.Observation.Original);
        Assert.Same(ScanCatalog.Factory.General, original.Rule);
        Assert.Equal(CandidateKind.StaleUserTemporaryFile, original.Kind);
        var grid = Grid(view);
        grid.SelectedItem = a;
        await Layout(view);
        Assert.Same(a, model.FocusedRow);
        Assert.Empty(model.ActionRows);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        Assert.False(model.PermanentDeleteCommand!.CanExecute(null));

        var button = await RowButton(view, b);
        var peer = Peer(button);
        Assert.True(peer.IsEnabled() && peer.IsKeyboardFocusable() && button.IsTabStop);
        Assert.False(button.IsDefault);
        var unmarkedName = peer.GetName();
        Assert.Contains(b.Name, unmarkedName, StringComparison.Ordinal);
        await Invoke(view, button);
        Assert.Contains(b.Name, peer.GetName(), StringComparison.Ordinal);
        Assert.NotEqual(unmarkedName, peer.GetName());
        Assert.Same(a, grid.SelectedItem);
        Assert.Same(a, model.FocusedRow);
        Assert.False(a.IsMarked);
        Assert.True(b.IsMarked);
        Assert.Same(b, Assert.Single(model.ActionRows));
        Assert.Empty(f.Presented);
        Assert.Empty(f.Recycle.Checked);
        Assert.Empty(f.Permanent.Checked);

        model.Search = a.Name;
        await Layout(view);
        Assert.Same(a, Assert.Single(model.VisibleRows));
        Assert.Equal(1, model.HiddenSelectionCount);
        foreach (var (id, method, operation) in new[]
        {
            ("InspectionRecycle", CleanupAction.Recycle, f.Recycle),
            ("InspectionPermanentDelete", CleanupAction.PermanentDelete, f.Permanent)
        })
        {
            var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(FindButton(view, id).Command);
            Assert.True(command.CanExecute(null));
            await command.ExecuteAsync(null);

            var review = Assert.Single(f.Presented, binding => binding.Review.Action == method).Review;
            Assert.Equal(f.Scope, Assert.Single(review.EffectiveRoots));
            var entry = Assert.Single(review.Entries);
            Assert.Same(original, entry.Original);
            Assert.Equal(f.B, entry.FullPath);
            Assert.True(entry.Hidden);
            Assert.Same(original, Assert.Single(operation.Checked));
            AssertCancelFirst(review, entry);
            Assert.Null(model.LastCleanup);
            Assert.Same(b, Assert.Single(model.ActionRows));
        }
        Assert.Equal(2, f.Presented.Count);
    });

    [Fact]
    public Task QueuedActivationCannotRetargetAfterNaturalContainerRecycling()
    {
        var viewport = new Rect(0, 0, 858, 623);
        return WithGeneral(async (f, view, model) =>
        {
            var grid = Grid(view);
            var active = model.VisibleRows[0];
            var original = model.VisibleRows[2];
            grid.SelectedItem = active;
            var button = await RowButton(view, original, viewport);
            var peer = Peer(button);
            var provider = Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
            Assert.Same(original, button.DataContext);
            Assert.True(peer.IsEnabled());
            Assert.Equal($"Marcar para revisión: {original.FullPath}", peer.GetName());
            Assert.Empty(model.ActionRows);
            Assert.True(Visuals(grid).OfType<DataGridRow>().Count() < model.VisibleRows.Length);
            var scroll = Assert.Single(Visuals(grid).OfType<ScrollViewer>());
            Assert.True(scroll.ScrollableHeight > 0);

            var markChanges = new List<string>();
            foreach (var row in model.VisibleRows)
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(InspectionRow.IsMarked))
                        markChanges.Add(row.FullPath);
                };
            var clicks = new List<int>();
            button.Click += (_, _) => clicks.Add(model.ActionRows.Length);

            provider.Invoke();
            Assert.Empty(markChanges);
            InspectionRow? rebound = null;
            for (var step = 1; step <= 8 && rebound is null; step++)
            {
                // Run normal scroll/layout without yielding to the queued Invoke.
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * step / 8);
                view.UpdateLayout();
                if (button.CommandParameter is InspectionRow row && !ReferenceEquals(row, original) &&
                    grid.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow container &&
                    ReferenceEquals(container.Item, row) && Visuals(container).Any(element => ReferenceEquals(element, button)))
                    rebound = row;
            }
            Assert.Empty(markChanges);
            await Layout(view, viewport);
            Assert.NotNull(rebound);
            Assert.Contains(rebound, model.VisibleRows);
            Assert.NotEqual(original.FullPath, rebound.FullPath);
            Assert.Empty(markChanges);
            Assert.Empty(model.ActionRows);
            Assert.Empty(clicks);

            Assert.Same(rebound, button.CommandParameter);
            Assert.Same(rebound, button.DataContext);
            Assert.Same(peer, Peer(button));
            Assert.Equal($"Marcar para revisión: {rebound.FullPath}", peer.GetName());
            provider.Invoke();
            Assert.Empty(markChanges);
            await Layout(view, viewport);
            Assert.Same(rebound, Assert.Single(model.ActionRows));
            Assert.Equal(rebound.FullPath, Assert.Single(markChanges));
            Assert.Equal(0, Assert.Single(clicks)); // The normal Click precedes the command.
            Assert.Equal("Incluido", peer.GetItemStatus());
            Assert.Same(active, grid.SelectedItem);
            Assert.Empty(f.Presented);
        }, additionalResults: 158, viewport: viewport);
    }

    [Fact]
    public Task EarlierScanAndBusyRowsCannotChangeCurrentMarks() => WithGeneral(async (f, view, model) =>
    {
        var old = Row(model, f.B);
        var command = Assert.IsAssignableFrom<ICommand>((await RowButton(view, old)).Command);
        Assert.True(command.CanExecute(old));
        (bool CanExecute, bool Marked)? duringScan = null;
        model.PropertyChanged += (_, args) =>
        {
            // This notification precedes retirement of the previous snapshot, so the
            // old row is still current and only the busy guard can refuse it.
            if (args.PropertyName != nameof(model.IsScanning) || !model.IsScanning)
                return;
            var canExecute = command.CanExecute(old);
            command.Execute(old);
            duringScan = (canExecute, old.IsMarked);
        };
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal<(bool, bool)?>((false, false), duringScan);

        var fresh = Row(model, f.B);
        Assert.NotSame(old, fresh);
        Assert.True(command.CanExecute(fresh));
        Assert.False(command.CanExecute(old));
        command.Execute(old); // Calling Execute directly must not rebind the path.
        Assert.False(old.IsMarked);
        Assert.False(fresh.IsMarked);
        Assert.Empty(model.ActionRows);
        Assert.Empty(f.Presented);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IneligibleAndPartialRowsCannotBeMarked(bool partial) => WithGeneral(async (f, view, model) =>
    {
        var row = Row(model, partial ? f.B : f.Neighbor);
        Assert.StartsWith(partial ? "Análisis parcial." : "Análisis completo.", model.StatusText);
        if (partial)
            Assert.Equal(CandidateKind.StaleUserTemporaryFile, row.Observation.Kind);
        else
            Assert.Equal(SkipReason.CustomRuleInspection, row.Observation.InspectionReason);
        Assert.False(row.CanMark);
        var button = await RowButton(view, row);
        var peer = Peer(button);
        Assert.False(peer.IsEnabled());
        var provider = Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
        Assert.Throws<ElementNotEnabledException>(provider.Invoke);
        var command = Assert.IsAssignableFrom<ICommand>(button.Command);
        Assert.False(command.CanExecute(row));
        command.Execute(row);
        Assert.False(row.IsMarked);
        Assert.Empty(model.ActionRows);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        Assert.False(model.PermanentDeleteCommand!.CanExecute(null));
        Assert.Empty(f.Presented);
    }, partial: partial, custom: !partial);

    [Fact]
    public Task RowUnmarkAndClearShareFocusBulkMarksAndRetireSimulation() => WithGeneral(async (f, view, model) =>
    {
        var a = Row(model, f.A);
        var b = Row(model, f.B);
        Grid(view).SelectedItem = a;
        await Layout(view);
        var focused = FindButton(view, "InspectionToggleItem");
        Assert.True(Peer(focused).IsKeyboardFocusable() && focused.IsTabStop);
        var direct = await RowButton(view, b);
        var unmarkedName = Peer(direct).GetName();
        await Invoke(view, FindButton(view, "InspectionSelectVisible"));
        Assert.True(a.IsMarked && b.IsMarked);
        Assert.NotEqual(unmarkedName, Peer(direct).GetName());
        await Invoke(view, focused);
        Assert.False(a.IsMarked);
        Assert.Same(b, Assert.Single(model.ActionRows));

        Assert.True(model.SimulateCommand.CanExecute(null));
        await model.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(model.Preview);
        Assert.Equal(f.B, Assert.Single(preview.Entries).FullPath);
        Assert.Equal(1, preview.CurrentCount);
        await Invoke(view, direct);
        Assert.False(b.IsMarked);
        Assert.Empty(model.ActionRows);
        Assert.Null(model.Preview);
        Assert.Equal(unmarkedName, Peer(direct).GetName());
        Assert.Same(a, model.FocusedRow);

        await Invoke(view, direct);
        await Invoke(view, FindButton(view, "InspectionClearSelection"));
        Assert.False(b.IsMarked);
        Assert.Equal(unmarkedName, Peer(direct).GetName());
        Assert.Empty(model.ActionRows);
        Assert.Empty(f.Presented);
    });

    [Fact]
    public Task RowMutationInvalidatesOpenReviewBeforeDeclining() => WithGeneral(async (f, view, model) =>
    {
        var a = Row(model, f.A);
        var b = Row(model, f.B);
        await Invoke(view, await RowButton(view, a));
        var command = Assert.IsAssignableFrom<ICommand>((await RowButton(view, b)).Command);
        (bool Before, bool After, bool Invalidated)? observed = null;
        f.DuringReview = binding =>
        {
            var before = binding.CanConfirm;
            command.Execute(b);
            observed = (before, binding.CanConfirm, binding.IsInvalidated);
        };

        await model.RecycleCommand!.ExecuteAsync(null);
        Assert.Equal<(bool, bool, bool)?>((true, false, true), observed);
        Assert.Same(a.Observation.Original, Assert.Single(Assert.Single(f.Presented).Review.Entries).Original);
        Assert.Contains(b, model.ActionRows);
        Assert.Null(model.LastCleanup);
    });

    [Fact]
    public Task SavedManualMarksDoNotTransferToStockResults() => OnSta(async () =>
    {
        var f = new Fixture(custom: false);
        // The unshown view cannot open a stock picker. Inject only the picker at the
        // model seam; keep the real saved root registry, scanner and manual mark setter.
        var project = Directory.CreateDirectory(Path.Combine(f.Root, "project")).FullName;
        var manualPath = Path.Combine(project, Path.GetFileName(f.B));
        f.WriteFixtureFile(manualPath);
        ApprovedRootRegistry Registry() => new(f.Settings, f.Protection);
        var registry = Registry();
        var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
        Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(snapshot, project, ScanSettings.Default).Status);
        using var model = new InspectionViewModel(new InspectionScanner(f.Scanner), f.Recycle, manualScanner: f.Scanner,
            recycle: f.Recycle, permanentDelete: f.Permanent, presentCleanup: f.Decline, pickManualFile: _ => manualPath);
        f.Bind(model);
        model.SetManualFileViewAttached(true);
        using var saved = new ApprovedRootsViewModel(Registry, model, () => null, () => true, () => { });
        await saved.RefreshCommand.ExecuteAsync(null);
        saved.SelectedRow = Assert.Single(saved.Rows);
        Assert.True(saved.UseCommand.CanExecute(null));
        await saved.UseCommand.ExecuteAsync(null);
        await PrepareAndAnalyze(model);
        Assert.True(model.PickManualFileCommand.CanExecute(null), model.ManualFiles.Status);
        await model.PickManualFileCommand.ExecuteAsync(null);
        var manual = Assert.Single(model.ManualFiles.Rows);
        Assert.Equal(manualPath, manual.FullPath);
        manual.IsMarked = true;
        Assert.True(manual.IsMarked);
        Assert.Empty(model.ActionRows);

        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([f.Scope]));
        await PrepareAndAnalyze(model);
        Assert.Equal(Path.GetFileName(manual.FullPath), Row(model, f.B).Name);
        Assert.Empty(model.ManualFiles.Rows);
        Assert.All(model.VisibleRows, row => Assert.False(row.IsMarked));
        Assert.Empty(model.ActionRows);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        Assert.False(model.PermanentDeleteCommand!.CanExecute(null));
        Assert.Empty(f.Presented);
        f.AssertUntouched();
    });

    private static Task WithGeneral(Func<Fixture, InspectionView, InspectionViewModel, Task> check,
        bool partial = false, bool custom = false, int additionalResults = 0, Rect? viewport = null) => OnSta(async () =>
    {
        var f = new Fixture(custom, additionalResults);
        var bounds = viewport ?? Viewport;
        using var view = new InspectionView(f.Scanner, f.Recycle, f.Permanent, f.Decline);
        using var source = new HwndSource(new HwndSourceParameters("Unshown General result marking")
        {
            WindowStyle = 0, Width = (int)bounds.Width, Height = (int)bounds.Height
        }) { RootVisual = view };
        Assert.Null(Window.GetWindow(view));
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        f.Bind(model);
        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots(partial ? [f.Scope, Path.Combine(f.Scope, "missing")] : [f.Scope]));
        await PrepareAndAnalyze(model);
        await Layout(view, bounds);
        try { await check(f, view, model); }
        finally { f.AssertUntouched(); }
    });

    private static async Task PrepareAndAnalyze(InspectionViewModel model)
    {
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
        await model.AnalyzeCommand.ExecuteAsync(null);
    }

    private static InspectionRow Row(InspectionViewModel model, string path) =>
        Assert.Single(model.VisibleRows, row => row.FullPath == path);

    private static DataGrid Grid(InspectionView view) => Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));

    private static async Task<Button> RowButton(InspectionView view, InspectionRow row, Rect? viewport = null)
    {
        var grid = Grid(view);
        grid.ScrollIntoView(row, grid.Columns[0]);
        await Layout(view, viewport);
        var container = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(row));
        var button = Assert.Single(Visuals(container).OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == RowMarkId);
        Assert.Same(row, button.CommandParameter);
        return button;
    }

    private static Button FindButton(InspectionView view, string id) =>
        Assert.Single(Visuals(view).OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == id);

    private static AutomationPeer Peer(Button button) =>
        Assert.IsAssignableFrom<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(button));

    private static async Task Invoke(InspectionView view, Button button)
    {
        Assert.True(button.IsEnabled);
        Assert.IsAssignableFrom<IInvokeProvider>(Peer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await Layout(view);
    }

    private static async Task Layout(InspectionView view, Rect? viewport = null)
    {
        var bounds = viewport ?? Viewport;
        view.Measure(bounds.Size);
        view.Arrange(bounds);
        await view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void AssertCancelFirst(CleanupReview review, CleanupReviewEntry entry)
    {
        var dialog = new CleanupConfirmationDialog(new CleanupReviewBinding(review));
        try
        {
            Assert.True(dialog.CancelButton.IsDefault && dialog.CancelButton.IsCancel);
            Assert.Same(dialog.CancelButton, FocusManager.GetFocusedElement(dialog));
            Assert.False(dialog.ActionButton.IsDefault);
            Assert.Same(entry, Assert.Single(dialog.Paths.Items.Cast<CleanupReviewEntry>()));
        }
        finally { dialog.Close(); }
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Visuals(child))
                yield return descendant;
        }
    }

    private static Task OnSta(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Exception? failure = null;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await test(); }
                catch (Exception error) { failure = error; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
            if (failure is null)
                completion.SetResult();
            else
                completion.SetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Fixture
    {
        private readonly DetectionCatalogStore store;
        private readonly List<string> files = [];
        internal string Root { get; }
        internal string Settings { get; }
        internal string Scope { get; }
        internal string A => Path.Combine(Scope, "a.tmp");
        internal string B => Path.Combine(Scope, "b.tmp");
        internal string Neighbor => Path.Combine(Scope, "neighbor.bin");
        internal ScanProtectionContext Protection { get; }
        internal WindowsScanner Scanner { get; }
        internal Tripwire Recycle { get; } = new();
        internal Tripwire Permanent { get; } = new();
        internal List<CleanupReviewBinding> Presented { get; } = [];
        internal Action<CleanupReviewBinding>? DuringReview { get; set; }

        internal Fixture(bool custom, int additionalResults = 0)
        {
            var parent = Assert.IsType<string>(Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT"));
            Assert.True(Path.IsPathFullyQualified(parent));
            var drive = new DriveInfo(Path.GetPathRoot(parent)!);
            Assert.NotEqual(Assert.IsType<string>(Environment.GetEnvironmentVariable("SystemDrive")), drive.Name.TrimEnd('\\'),
                StringComparer.OrdinalIgnoreCase);
            Assert.Equal(DriveType.Fixed, drive.DriveType);
            Assert.Equal("NTFS", drive.DriveFormat);
            for (var dir = new DirectoryInfo(parent); dir is not null; dir = dir.Parent)
                Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
            Root = Path.Combine(parent, $"mr77-{Guid.NewGuid():N}");
            Assert.False(Directory.Exists(Root) || File.Exists(Root));
            var temp = Path.Combine(Root, "temp");
            Scope = Directory.CreateDirectory(Path.Combine(temp, "selected")).FullName;
            Settings = Directory.CreateDirectory(Path.Combine(Root, "prefs")).FullName;
            var settingsPath = Path.Combine(Settings, "settings.json");
            File.WriteAllText(settingsPath, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            foreach (var path in new[] { A, B, Neighbor })
                WriteFixtureFile(path);
            for (var index = 0; index < additionalResults; index++)
                WriteFixtureFile(Path.Combine(Scope, $"row_{index:D3}__A.tmp"));
            Protection = new ScanProtectionContext(temp, [Settings], settingsPath);
            Scanner = WindowsScanner.CreateIsolatedPermanentScanner(Protection, TimeProvider.System);
            store = new DetectionCatalogStore(Settings);
            if (custom)
            {
                var rule = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "fixture", "*.bin", 0, 4));
                var initial = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
                Assert.Equal(CatalogStatus.Ready, store.Save(initial, initial.Catalog.WithRules([rule])).Status);
            }
        }

        internal void Bind(InspectionViewModel model)
        {
            var preferences = new InspectionPreferences(() => store);
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
            model.BindPreferences(preferences);
        }

        internal void WriteFixtureFile(string path)
        {
            Assert.InRange(path.Length, 1, 259);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
                writer.Write(Payload(path));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            files.Add(path);
        }

        internal bool Decline(CleanupReviewBinding binding)
        {
            Presented.Add(binding);
            DuringReview?.Invoke(binding);
            return false;
        }

        internal void AssertUntouched()
        {
            Assert.Equal(0, Recycle.ForbiddenCalls + Permanent.ForbiddenCalls);
            Assert.All(files, path => Assert.Equal(Payload(path), File.ReadAllText(path)));
            // The authorized isolated runner owns these fixture paths, including cleanup.
        }

        private static string Payload(string path) => "Synthetic MR77: " + Path.GetFileName(path);
    }

    private sealed class Tripwire : IManualCleanupOperation, IInspectionPathActions
    {
        internal List<CleanItem> Checked { get; } = [];
        internal int ForbiddenCalls { get; private set; }

        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item)
        {
            Checked.Add(item);
            return null;
        }

        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            throw Unexpected();

        public void Copy(string path) => throw Unexpected();
        public void OpenFolder(string folder) => throw Unexpected();

        private InvalidOperationException Unexpected()
        {
            ForbiddenCalls++;
            return new InvalidOperationException("No dispatch, clipboard or folder opening is allowed.");
        }
    }
}

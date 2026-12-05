using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class InspectionFolderReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyTheObservedImmediateFolderIsStagedAndCleanupStillRequiresConfirmation(bool partial) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var operation = new NoCleanup();
        var confirmations = 0;
        using var model = fixture.CreateModel(operation, review =>
        {
            confirmations++;
            Assert.Equal(fixture.File, Assert.Single(review.Review.Entries).FullPath);
            return false;
        });
        fixture.BindPreferences(model);
        Assert.True(model.AddRoots([fixture.Temp]));
        await fixture.BroadScan(model, partial);
        var diagnosis = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        Assert.Equal(partial ? ScanStatus.Partial : ScanStatus.Complete, diagnosis.Status);
        Assert.Equal(2, diagnosis.Groups.Length);
        var group = Assert.Single(diagnosis.Groups, group => group.Folder == fixture.Folder);
        Assert.Equal(InspectionFamily.FactoryTemporary, group.Family);
        model.FocusedRow = Assert.Single(model.VisibleRows, row => row.FullPath == fixture.File);
        AssertNoActions(model);
        model.Search = "not in either observation";
        Assert.Empty(model.VisibleRows);

        Select(model, group);
        Assert.True(Command(model).CanExecute(null));
        var reads = fixture.PreferenceReads;
        await Command(model).ExecuteAsync(null);

        Assert.Equal(reads + 1, fixture.PreferenceReads); // Only the preference guard; no prepare or scan.
        Assert.Equal(CleanMode.General, model.Mode);
        Assert.Equal(ManualScopeKind.Folders, model.ScopeKind);
        Assert.Equal(fixture.Folder, Assert.Single(model.Roots));
        Assert.Equal("", model.VolumeInput);
        Assert.Null(model.Diagnostics);
        Assert.Empty(model.EffectiveScope);
        Assert.Empty(model.Omissions);
        Assert.Null(model.FocusedRow);
        Assert.False(model.IsScanning);
        Assert.Equal(default, model.Progress);
        Assert.Contains("Revise el alcance", model.StatusText);
        Assert.False(Command(model).CanExecute(null));
        model.Search = "";
        Assert.Empty(model.VisibleRows);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Empty(model.VisibleRows);
        AssertNoActions(model);

        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.Equal(fixture.Folder, Assert.Single(model.EffectiveScope));
        Assert.Empty(model.VisibleRows);
        AssertNoActions(model);
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        model.FocusedRow = Assert.Single(model.VisibleRows);
        Assert.Equal(fixture.File, model.FocusedRow.FullPath);
        Assert.False(model.RecycleCommand!.CanExecute(null));
        Assert.True(model.ToggleFocusedCommand.CanExecute(null));
        model.ToggleFocusedCommand.Execute(null);
        Assert.True(model.RecycleCommand.CanExecute(null));
        await model.RecycleCommand.ExecuteAsync(null);
        Assert.Equal(1, confirmations);
        Assert.Equal(0, operation.Executions);
        Assert.Equal("selected fixture", File.ReadAllText(fixture.File));
        Assert.Equal("other fixture", File.ReadAllText(fixture.OtherFile));
    });

    [Fact]
    public Task DetachedValueEqualGroupsAndOldRowsCannotBeSelected() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        await fixture.BroadScan(model);
        var first = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        var old = Assert.Single(first.Groups, group => group.Folder == fixture.Folder);
        var forged = old with { };
        Assert.Equal(old, forged);
        await RejectSelection(model, forged);
        await model.AnalyzeCommand.ExecuteAsync(null);
        var current = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        Assert.Equal(old, current);
        Assert.NotSame(old, current);
        await RejectSelection(model, old);

        Select(model, current);
        Assert.True(Command(model).CanExecute(null));
        model.Mode = CleanMode.AiDev;
        Assert.Null(model.Diagnostics);
        await RejectSelection(model, current);
        Assert.Equal(CleanMode.AiDev, model.Mode);
    });

    [Theory]
    [InlineData(null)]
    [InlineData(@"D:\")]
    [InlineData(@"D:\folder\..\parent")]
    [InlineData(@"D:relative")]
    [InlineData(@"D:\folder:stream")]
    [InlineData(@"\\server\share\dir")]
    public Task MissingRootAndMalformedParentCannotStage(string? folder) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        await fixture.BroadScan(model);
        var group = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        var invalid = group with { Folder = folder };
        Assert.False(InspectionViewModel.IsReviewableFolderGroup(invalid));
        await RejectSelection(model, invalid);
    });

    [Fact]
    public Task GenuineCustomGroupsCannotStage() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        var current = Assert.IsType<CatalogSnapshot>(fixture.Store.Open().Snapshot);
        var custom = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "personalizada", "*.txt", 0, 8));
        var saved = fixture.Store.Save(current, current.Catalog.WithRules([custom]));
        Assert.Equal(CatalogStatus.Ready, saved.Status);
        File.WriteAllText(fixture.CustomFile, "custom fixture");
        fixture.BindPreferences(model);
        await fixture.BroadScan(model);
        var group = Assert.Single(model.Diagnostics!.Groups, group => group.Family == InspectionFamily.Custom);
        Assert.Equal(fixture.Folder, group.Folder);
        Assert.False(InspectionViewModel.IsReviewableFolderGroup(group));
        await RejectSelection(model, group);
    });

    [Fact]
    public Task DotnetDiagnosisGroupsNeverQualifyForTheShortcut() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        await fixture.BroadScan(model);
        var dotnet = new InspectionObservation(Path.Combine(fixture.Folder, "output.dat"), "dotnet_obj", "dotnet",
            RiskLevel.Low, CandidateKind.InspectionOnly, new(Guid.NewGuid(), 1, Guid.NewGuid()), 1, default,
            SkipReason.ArtifactProvenanceUnverified, false);
        var diagnosis = InspectionDiagnosis.FromObservations(CleanMode.AiDev, ManualScopeKind.Volumes,
            ScanStatus.Complete, [], [], [dotnet]);
        var group = Assert.Single(diagnosis.Groups);
        Assert.Equal(InspectionFamily.Dotnet, group.Family);
        Assert.False(InspectionViewModel.IsReviewableFolderGroup(group));
        await RejectSelection(model, group);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RefusedAndCancelledRescansCannotStage(bool cancel) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        await fixture.BroadScan(model);
        var group = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        Select(model, group);
        Assert.True(Command(model).CanExecute(null));
        if (cancel)
        {
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(InspectionViewModel.StatusText) && model.IsScanning)
                    model.CancelScanCommand.Execute(null);
            };
        }
        else
            File.WriteAllText(fixture.Settings, "malformed fixture");
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Null(model.Diagnostics);
        Assert.Contains(model.Omissions, omission => omission.Reason == (cancel ? SkipReason.Cancelled : SkipReason.SettingsUnavailable));
        await RejectSelection(model, group);
    });

    [Fact]
    public Task BusyPublicationCannotStageAndReentrantScopeChangeWinsDuringInvalidation() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        var checkedBusy = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.Diagnostics) && model.Diagnostics is { } diagnosis)
            {
                Assert.True(model.IsScanning);
                var row = Assert.Single(diagnosis.Groups, group => group.Folder == fixture.Folder);
                Select(model, row);
                Assert.False(Command(model).CanExecute(null));
                Assert.True(Command(model).ExecuteAsync(null).IsCompletedSuccessfully);
                Assert.Empty(model.Roots);
                checkedBusy = true;
            }
        };
        await fixture.BroadScan(model);
        Assert.True(checkedBusy);
        Select(model, Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder));
        Assert.True(Command(model).CanExecute(null));
        var superseded = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.EffectiveScope) && !superseded)
            {
                superseded = true;
                model.ScopeKind = ManualScopeKind.WholeComputer;
            }
        };
        await Command(model).ExecuteAsync(null);
        Assert.True(superseded);
        Assert.Equal(ManualScopeKind.WholeComputer, model.ScopeKind);
        Assert.Empty(model.Roots);
        Assert.Empty(model.VisibleRows);
        Assert.Null(model.Diagnostics);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
    });

    [Fact]
    public Task ChangedVolumeInputCannotStageFromItsNotification() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        await fixture.BroadScan(model);
        Select(model, Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder));
        Assert.True(Command(model).CanExecute(null));
        var attempted = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.VolumeInput) && !attempted)
            {
                attempted = true;
                Assert.False(Command(model).CanExecute(null));
                Assert.True(Command(model).ExecuteAsync(null).IsCompletedSuccessfully);
            }
        };
        model.VolumeInput = "edited-volume";
        Assert.True(attempted);
        Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
        Assert.Equal("edited-volume", model.VolumeInput);
        Assert.Empty(model.Roots);
        Assert.Null(model.Diagnostics);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClearingTheSelectionBeforeDiagnosisRetirementCannotStage(bool useBoundPicker) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var view = useBoundPicker ? new InspectionView(fixture.Scanner) : null;
        using var source = view is null ? null : new HwndSource(new HwndSourceParameters("Folder review selection")
        {
            WindowStyle = 0, Width = 858, Height = 623
        });
        if (source is not null)
            source.RootVisual = view;
        using var standaloneModel = view is null ? fixture.CreateModel() : null;
        var model = standaloneModel ?? Assert.IsType<InspectionViewModel>(view!.DataContext);
        await fixture.BroadScan(model);
        var diagnosis = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        var group = Assert.Single(diagnosis.Groups, group => group.Folder == fixture.Folder);
        var originalUnits = model.VolumeInput;
        var picker = view is null ? null : Find<ComboBox>(view, "InspectionDiagnosticFolder");
        if (picker is null)
            Select(model, group);
        else
        {
            Find<Expander>(view!, "InspectionDiagnostics").IsExpanded = true;
            picker.SelectedItem = group;
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        Assert.Same(group, model.SelectedDiagnosticGroup);
        Assert.True(Command(model).CanExecute(null));

        var cleared = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(InspectionViewModel.EffectiveScope) || cleared ||
                !ReferenceEquals(diagnosis, model.Diagnostics))
                return;
            cleared = true;
            Assert.Same(group, model.SelectedDiagnosticGroup);
            if (picker is null)
                model.SelectedDiagnosticGroup = null;
            else
                picker.SelectedItem = null;
            Assert.Null(model.SelectedDiagnosticGroup);
        };
        await Command(model).ExecuteAsync(null);

        Assert.True(cleared);
        Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
        Assert.Equal(originalUnits, model.VolumeInput);
        Assert.Empty(model.Roots);
        Assert.Null(model.Diagnostics);
        Assert.Empty(model.EffectiveScope);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
        Assert.False(Command(model).CanExecute(null));
        AssertNoActions(model);
    });

    [Fact]
    public Task CopyInProgressCannotOverlapFolderStaging() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = false;
        fixture.BindPreferences(model, () =>
        {
            if (Volatile.Read(ref blocking))
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(4)))
                    throw new TimeoutException();
            }
        });
        await fixture.BroadScan(model);
        Select(model, Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder));
        model.FocusedRow = Assert.Single(model.VisibleRows, row => row.FullPath == fixture.File);
        Volatile.Write(ref blocking, true);
        var copy = model.CopyFocusedCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(Command(model).CanExecute(null));
            Assert.True(Command(model).ExecuteAsync(null).IsCompletedSuccessfully);
            Assert.Empty(model.Roots);
        }
        finally { release.Set(); }
        await copy;
        Assert.True(Command(model).CanExecute(null));
    });

    [Theory]
    [InlineData("selection")]
    [InlineData("preferences")]
    public Task ADelayedGuardCannotStageAfterSelectionOrPreferencesChange(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = false;
        var gate = fixture.BindPreferences(model, () =>
        {
            if (Volatile.Read(ref stop))
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(4)))
                    throw new TimeoutException();
            }
        });
        await fixture.BroadScan(model);
        var group = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        Select(model, group);
        Assert.True(Command(model).CanExecute(null));
        Volatile.Write(ref stop, true);
        var pending = Command(model).ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(Command(model).CanExecute(null));
            if (change == "selection")
                Select(model, Assert.Single(model.Diagnostics.Groups, row => row.Folder != fixture.Folder));
            else
                gate.Update(new(RuleEditorChange.Checking, null, gate.Snapshot, null));
        }
        finally { release.Set(); }
        await pending;
        Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
        Assert.Empty(model.Roots);
        if (change == "preferences")
            Assert.Null(model.Diagnostics);
        AssertNoActions(model);
    });

    [Fact]
    public Task ChangedPreferencesOnDiskDiscardTheOffer() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        var gate = fixture.BindPreferences(model);
        await fixture.BroadScan(model);
        Select(model, Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder));
        Assert.True(Command(model).CanExecute(null));
        File.WriteAllText(fixture.Settings, "unavailable fixture");
        await Command(model).ExecuteAsync(null);
        Assert.Null(gate.Snapshot);
        Assert.Null(model.Diagnostics);
        Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
        Assert.Empty(model.Roots);
        Assert.False(model.PrepareScopeCommand.CanExecute(null));
    });

    [Fact]
    public Task CancellingAtDiagnosisPublicationCannotLeaveAnEnabledShortcut() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = fixture.CreateModel();
        InspectionDiagnosticGroup? observed = null;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(InspectionViewModel.Diagnostics) || model.Diagnostics is not { } diagnosis)
                return;
            observed = Assert.Single(diagnosis.Groups, group => group.Folder == fixture.Folder);
            model.CancelScanCommand.Execute(null);
        };
        await fixture.BroadScan(model);
        await RejectSelection(model, Assert.IsType<InspectionDiagnosticGroup>(observed));
    });

    [Fact]
    public Task PopulatedMinimumViewProvidesKeyboardShortcutAndPreservesThePanes() => OnSta(async () =>
    {
        const int width = 858, height = 623;
        using var fixture = new Fixture();
        using var view = new InspectionView(fixture.Scanner);
        using var source = new HwndSource(new HwndSourceParameters("Folder review layout")
        {
            WindowStyle = 0, Width = width, Height = height
        });
        source.RootVisual = view;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await fixture.BroadScan(model);
        var viewport = new Rect(0, 0, width, height);
        view.Measure(viewport.Size);
        view.Arrange(viewport);
        var diagnosis = Find<Expander>(view, "InspectionDiagnostics");
        diagnosis.IsExpanded = true;
        view.UpdateLayout();
        var details = Find<ListBox>(view, "InspectionDiagnosticsDetails");
        var picker = Find<ComboBox>(view, "InspectionDiagnosticFolder");
        var shortcut = Find<Button>(view, "InspectionReviewFolder");
        Assert.False(shortcut.IsEnabled);
        Assert.Equal("Revisar para limpiar", UIElementAutomationPeer.CreatePeerForElement(shortcut)!.GetName());
        Assert.True(picker.Focusable && picker.IsTabStop && shortcut.Focusable && shortcut.IsTabStop);
        Assert.False(picker.IsEditable);
        Assert.True(details.MaxHeight <= 174);
        picker.SelectedItem = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(shortcut.IsEnabled);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Null(picker.SelectedItem);
        Assert.Null(model.SelectedDiagnosticGroup);
        Assert.False(shortcut.IsEnabled);
        picker.SelectedItem = Assert.Single(model.Diagnostics!.Groups, group => group.Folder == fixture.Folder);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(shortcut.IsEnabled);
        var controls = Find<ScrollViewer>(view, "InspectionControls");
        var clip = Assert.IsType<ScrollContentPresenter>(controls.Template.FindName("PART_ScrollContentPresenter", controls));
        foreach (var control in new FrameworkElement[] { picker, shortcut, details, Find<Button>(view, "InspectionPreviewScope") })
        {
            control.BringIntoView();
            view.UpdateLayout();
            AssertFits(control, clip, new Rect(clip.RenderSize));
        }
        shortcut.BringIntoView();
        view.UpdateLayout();
        Assert.Same(shortcut, picker.PredictFocus(FocusNavigationDirection.Right));
        foreach (var id in new[] { "InspectionResults", "InspectionSimulate", "InspectionRecycleUnavailable",
                     "InspectionPermanentDeleteUnavailable", "InspectionPreviewSummary" })
            AssertFits(Find<FrameworkElement>(view, id), view, viewport);

        Assert.Same(Command(model), shortcut.Command);
        await Command(model).ExecuteAsync(shortcut.CommandParameter);
        view.UpdateLayout();
        Assert.Null(picker.SelectedItem);
        Assert.Null(model.SelectedDiagnosticGroup);
        Assert.Equal(fixture.Folder, Assert.Single(model.Roots));
        Assert.False(shortcut.IsVisible);
        Assert.False(shortcut.IsEnabled);
        var review = Find<Button>(view, "InspectionPreviewScope");
        Assert.True(review.IsEnabled && review.Focusable && review.IsTabStop);
        review.BringIntoView();
        view.UpdateLayout();
        AssertFits(review, clip, new Rect(clip.RenderSize));
        Assert.False(Find<Button>(view, "InspectionAnalyze").IsEnabled);
    });

    private static AsyncRelayCommand Command(InspectionViewModel model) => model.ReviewFolderCommand;

    private static void Select(InspectionViewModel model, InspectionDiagnosticGroup group) =>
        model.SelectedDiagnosticGroup = group;

    private static async Task RejectSelection(InspectionViewModel model, InspectionDiagnosticGroup group)
    {
        Select(model, group);
        Assert.False(Command(model).CanExecute(null));
        await Command(model).ExecuteAsync(null);
        Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
        Assert.Empty(model.Roots);
    }

    private static void AssertNoActions(InspectionViewModel model)
    {
        Assert.Empty(model.ActionRows);
        Assert.False(model.ToggleFocusedCommand.CanExecute(null));
        Assert.False(model.SelectVisibleCommand.CanExecute(null));
        Assert.False(model.SimulateCommand.CanExecute(null));
        Assert.Null(model.Preview);
        Assert.False(model.RecycleCommand?.CanExecute(null) ?? false);
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

    private static void AssertFits(FrameworkElement element, Visual ancestor, Rect viewport)
    {
        var bounds = element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
        Assert.True(element.IsVisible && bounds.Width > 0 && bounds.Height > 0 && viewport.Contains(bounds),
            $"{AutomationProperties.GetAutomationId(element)} ({bounds}) must fit in {viewport}.");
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

    private sealed class NoPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException();
        public void OpenFolder(string path) => throw new InvalidOperationException();
    }

    private sealed class NoCleanup : IManualCleanupOperation
    {
        internal int Executions { get; private set; }
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => null;
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission)
        {
            Executions++;
            throw new InvalidOperationException("Cleanup must not run.");
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."),
            $"folder-review-{Guid.NewGuid():N}");
        private int preferenceReads;
        internal string Temp => Path.Combine(root, "temp");
        internal string Folder => Path.Combine(Temp, "parent", "selected");
        internal string OtherFolder => Path.Combine(Temp, "other");
        internal string File => Path.Combine(Folder, "old.tmp");
        internal string OtherFile => Path.Combine(OtherFolder, "old.tmp");
        internal string CustomFile => Path.Combine(Folder, "custom.txt");
        internal string Settings => Path.Combine(root, "settings.json");
        internal WindowsScanner Scanner { get; }
        internal DetectionCatalogStore Store { get; }
        internal int PreferenceReads => Volatile.Read(ref preferenceReads);

        internal Fixture()
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(OtherFolder);
            System.IO.File.WriteAllText(Settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            System.IO.File.WriteAllText(File, "selected fixture");
            System.IO.File.WriteAllText(OtherFile, "other fixture");
            foreach (var path in new[] { File, OtherFile })
                System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            Scanner = new(new ScanProtectionContext(Temp, [], Settings));
            Store = new(root);
        }

        internal InspectionViewModel CreateModel(NoCleanup? operation = null, Func<CleanupReviewBinding, bool>? presenter = null) =>
            new(new InspectionScanner(Scanner), new NoPathActions(), manualScanner: Scanner,
                recycle: operation, presentCleanup: presenter);

        internal InspectionPreferences BindPreferences(InspectionViewModel model, Action? onRead = null)
        {
            var gate = new InspectionPreferences(() =>
            {
                Interlocked.Increment(ref preferenceReads);
                onRead?.Invoke();
                return Store;
            });
            gate.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, Assert.IsType<CatalogSnapshot>(Store.Open().Snapshot)));
            model.BindPreferences(gate);
            gate.Changed += model.OnPreferencesChanged;
            return gate;
        }

        internal async Task BroadScan(InspectionViewModel model, bool partial = false)
        {
            model.Mode = CleanMode.General;
            model.ScopeKind = ManualScopeKind.Volumes;
            model.VolumeInput = Path.GetPathRoot(root)! + (partial ? ";not-a-volume" : "");
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.NotNull(model.Diagnostics);
        }

        public void Dispose()
        {
            foreach (var file in new[] { File, OtherFile, CustomFile, Settings,
                         Path.Combine(root, "detection-catalog.json"), Path.Combine(root, "detection-catalog.lock") })
                System.IO.File.Delete(file);
            foreach (var path in new[] { Folder, Path.GetDirectoryName(Folder)!, OtherFolder, Temp, root })
                Directory.Delete(path);
        }
    }
}

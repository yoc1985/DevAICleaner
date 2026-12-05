using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

[Collection("Closeout WPF")]
public sealed class ApprovedRootsWorkflowTests
{
    [Fact]
    public Task CancelAndPickingAloneDoNotWriteOrChangeAnOrdinaryScope() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var inspection = fixture.CreateInspection();
        Assert.True(inspection.AddRoots([fixture.Folder]));
        var pickup = (string?)null;
        using var model = fixture.CreateSaved(inspection, () => pickup);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(fixture.Temp, model.GeneralTemp);
        Assert.Empty(model.Rows);
        model.PickCommand.Execute(null);
        Assert.Null(model.PendingPath);
        Assert.False(model.ApproveCommand.CanExecute(null));
        pickup = fixture.Temp;
        model.PickCommand.Execute(null);
        Assert.Null(model.PendingPath);
        Assert.False(model.ApproveCommand.CanExecute(null));
        pickup = fixture.Folder;
        model.PickCommand.Execute(null);
        Assert.Equal(fixture.Folder, model.PendingPath);
        Assert.True(model.ApproveCommand.CanExecute(null));
        Assert.False(model.UseCommand.CanExecute(null));
        Assert.False(File.Exists(fixture.RegistryFile));
        Assert.Equal(fixture.Folder, Assert.Single(inspection.Roots));
        Assert.Empty(inspection.EffectiveScope);
        Assert.False(inspection.AnalyzeCommand.CanExecute(null));
    });

    [Fact]
    public Task PersistedUseStagesExactlyOneFolderAndRequiresExplicitReviewAndAnalysis() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var inspection = fixture.CreateInspection();
        var switches = 0;
        using (var original = fixture.CreateSaved(inspection, () => fixture.Folder))
        {
            await original.RefreshCommand.ExecuteAsync(null);
            original.PickCommand.Execute(null);
            await original.ApproveCommand.ExecuteAsync(null);
            Assert.Single(original.Rows);
            Assert.Empty(inspection.Roots);
            Assert.False(inspection.IsScanning);
        }
        inspection.Mode = CleanMode.General;
        inspection.ScopeKind = ManualScopeKind.Volumes;
        inspection.VolumeInput = Path.GetPathRoot(fixture.Temp)!;
        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        Assert.NotNull(inspection.Diagnostics);
        using var model = fixture.CreateSaved(inspection, show: () => switches++);
        await SelectAndUse(model);
        Assert.Equal(1, switches);
        Assert.Equal(CleanMode.AiDev, inspection.Mode);
        Assert.Equal(ManualScopeKind.Folders, inspection.ScopeKind);
        Assert.Equal(fixture.Folder, Assert.Single(inspection.Roots));
        Assert.Equal("", inspection.VolumeInput);
        Assert.Null(inspection.Diagnostics);
        Assert.Empty(inspection.EffectiveScope);
        Assert.Empty(inspection.VisibleRows);
        Assert.False(inspection.IsScanning);
        Assert.True(inspection.PrepareScopeCommand.CanExecute(null));
        Assert.False(inspection.AnalyzeCommand.CanExecute(null));
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        Assert.Empty(inspection.VisibleRows);
        await ReviewAndAnalyze(inspection);
        Assert.Equal(fixture.File, Assert.Single(inspection.VisibleRows).FullPath);
        Assert.False(inspection.SelectVisibleCommand.CanExecute(null));
        Assert.Equal("fixture", File.ReadAllText(fixture.File));
    });

    [Fact]
    public Task DetachedRowsAndOldRevisionsDoNotStage() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        await model.RefreshCommand.ExecuteAsync(null);
        var old = Assert.Single(model.Rows);
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedRow = old;
        Assert.Null(model.SelectedRow);
        Assert.False(model.UseCommand.CanExecute(null));
        model.SelectedRow = Assert.Single(model.Rows);
        fixture.SaveFolder(Directory.CreateDirectory(Path.Combine(fixture.Folder, "Child")).FullName);
        await model.UseCommand.ExecuteAsync(null);
        Assert.Empty(inspection.Roots);
        Assert.False(inspection.AnalyzeCommand.CanExecute(null));
        Assert.Equal(2, model.Rows.Length);
    });

    [Fact]
    public Task UsingAReplacedRootOrAnUnavailablePreferenceRevisionCannotStage() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        await model.RefreshCommand.ExecuteAsync(null);
        var old = Assert.Single(model.Rows);
        Assert.True(old.IsVerified);
        fixture.ReplaceFolder();
        model.SelectedRow = old;
        await model.UseCommand.ExecuteAsync(null);
        Assert.Empty(inspection.Roots);
        var invalid = Assert.Single(model.Rows);
        Assert.False(invalid.IsVerified);
        model.SelectedRow = invalid;
        Assert.False(model.UseCommand.CanExecute(null));
        Assert.True(model.RevokeCommand.CanExecute(null));
        await model.RevokeCommand.ExecuteAsync(null);

        fixture.SaveFolder();
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedRow = Assert.Single(model.Rows);
        fixture.ChangePreferences();
        await model.UseCommand.ExecuteAsync(null);
        Assert.Empty(inspection.Roots);
        Assert.False(inspection.PrepareScopeCommand.CanExecute(null));
        Assert.False(model.UseCommand.CanExecute(null));
    });

    [Fact]
    public Task SwitchingFromAnOrdinaryMarkedScopeRetiresItsResultsAndMarks() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        inspection.Mode = CleanMode.General;
        Assert.True(inspection.AddRoots([fixture.Temp]));
        await ReviewAndAnalyze(inspection);
        inspection.FocusedRow = Assert.Single(inspection.VisibleRows);
        Assert.True(inspection.ToggleFocusedCommand.CanExecute(null));
        inspection.ToggleFocusedCommand.Execute(null);
        Assert.Single(inspection.ActionRows);
        using var model = fixture.CreateSaved(inspection);
        await SelectAndUse(model);
        Assert.Equal(fixture.Folder, Assert.Single(inspection.Roots));
        Assert.Empty(inspection.VisibleRows);
        Assert.Empty(inspection.ActionRows);
        Assert.Null(inspection.FocusedRow);
        Assert.False(inspection.AnalyzeCommand.CanExecute(null));
        Assert.True(File.Exists(fixture.TempFile));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LocalRevocationRetiresOnlyDerivedScopes(bool derived) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        if (derived)
            await SelectAndUse(model);
        else
        {
            Assert.True(inspection.AddRoots([fixture.Folder]));
            await model.RefreshCommand.ExecuteAsync(null);
            model.SelectedRow = Assert.Single(model.Rows);
        }
        await ReviewAndAnalyze(inspection);
        inspection.FocusedRow = Assert.Single(inspection.VisibleRows);
        await model.RevokeCommand.ExecuteAsync(null);
        Assert.Empty(model.Rows);
        Assert.Equal(!derived, inspection.AnalyzeCommand.CanExecute(null));
        Assert.Equal(derived, inspection.Roots.IsEmpty);
        Assert.Equal(derived, inspection.VisibleRows.IsEmpty);
        Assert.Equal(derived, inspection.FocusedRow is null);
        Assert.Empty(inspection.ActionRows);
        Assert.Equal("fixture", File.ReadAllText(fixture.File));
    });

    [Theory]
    [InlineData("review")]
    [InlineData("analyze")]
    [InlineData("refresh")]
    public Task ExternalRevocationIsRecheckedBeforeReviewAnalysisAndAtRefresh(string boundary) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        await SelectAndUse(model);
        if (boundary != "review")
            await inspection.PrepareScopeCommand.ExecuteAsync(null);
        if (boundary == "refresh")
            await inspection.AnalyzeCommand.ExecuteAsync(null);
        fixture.RevokeFolder();
        await (boundary switch
        {
            "review" => inspection.PrepareScopeCommand,
            "analyze" => inspection.AnalyzeCommand,
            _ => model.RefreshCommand
        }).ExecuteAsync(null);
        AssertRetired(inspection);
    });

    [Fact]
    public Task ExternalRevocationDuringAnalysisDiscardsCompletedResults() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        var reads = 0;
        var revokeOn = -1;
        using var inspection = fixture.CreateInspection(() =>
        {
            if (Interlocked.Increment(ref reads) == Volatile.Read(ref revokeOn))
                fixture.RevokeFolder();
        });
        using var model = fixture.CreateSaved(inspection);
        await SelectAndUse(model);
        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(inspection.AnalyzeCommand.CanExecute(null));
        revokeOn = reads + 2; // The post-scan preference check; the scan has already returned.
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(revokeOn, reads);
        AssertRetired(inspection);
    });

    [Fact]
    public Task ReentrantScopeEditAtResultPublicationDoesNotRepublishInvalidatedRows() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        await SelectAndUse(model);
        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(inspection.AnalyzeCommand.CanExecute(null));
        var superseded = false;
        inspection.PropertyChanging += (_, args) =>
        {
            if (!superseded && args.PropertyName == nameof(InspectionViewModel.VisibleRows))
            {
                superseded = true;
                inspection.Mode = CleanMode.General;
            }
        };
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(superseded);
        Assert.Equal(CleanMode.General, inspection.Mode);
        AssertRetired(inspection);
    });

    [Theory]
    [InlineData("owner")]
    [InlineData("selection")]
    [InlineData("scope")]
    [InlineData("revocation")]
    [InlineData("dispose")]
    public Task DelayedUseCannotOverwriteAChangedOwnerSelectionOrScope(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var inspection = fixture.CreateInspection(() =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(4)))
                throw new TimeoutException();
        });
        var switches = 0;
        using var model = fixture.CreateSaved(inspection, show: () => switches++);
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedRow = Assert.Single(model.Rows);
        var use = model.UseCommand.ExecuteAsync(null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (change == "owner")
                model.RetireView();
            else if (change == "selection")
                model.SelectedRow = null;
            else if (change == "revocation")
                fixture.RevokeFolder();
            else if (change == "dispose")
                model.Dispose();
            else
                inspection.ScopeKind = ManualScopeKind.WholeComputer;
        }
        finally { release.Set(); }
        await use;
        Assert.Equal(0, switches);
        Assert.Empty(inspection.Roots);
        Assert.False(inspection.AnalyzeCommand.CanExecute(null));
        Assert.Equal(change == "scope" ? ManualScopeKind.WholeComputer : ManualScopeKind.Folders, inspection.ScopeKind);
    });

    [Fact]
    public Task MalformedRegistryRefreshRetiresStagedScopeButNeverRestoresGrants() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var model = fixture.CreateSaved(inspection);
        await SelectAndUse(model);
        await ReviewAndAnalyze(inspection);
        File.WriteAllText(fixture.RegistryFile, "broken");
        await model.RefreshCommand.ExecuteAsync(null);
        AssertRetired(inspection);
        Assert.Empty(model.Rows);
        Assert.False(model.UseCommand.CanExecute(null));
        Assert.Equal("broken", File.ReadAllText(fixture.RegistryFile));
    });

    [Fact]
    public Task PopulatedMinimumViewportHasReachableNamedActionsAndAnInformationalTempSuggestion() => OnSta(async () =>
    {
        const int width = 858, height = 605;
        using var fixture = new Fixture();
        fixture.SaveFolder();
        using var inspection = fixture.CreateInspection();
        using var view = fixture.CreateView(inspection);
        using var source = new HwndSource(new HwndSourceParameters("Saved-root viewport")
        {
            WindowStyle = 0, Width = width, Height = height
        });
        source.RootVisual = view;
        var model = Assert.IsType<ApprovedRootsViewModel>(view.DataContext);
        if (model.RefreshCommand.CanExecute(null))
            await model.RefreshCommand.ExecuteAsync(null);
        if (model.RefreshCommand.ExecutionTask is { } refresh)
            await refresh;
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var list = Assert.IsType<ListBox>(view.FindName("SavedFolders"));
        var temp = Find<TextBlock>(view, "ApprovedRootGeneralTemp");
        Assert.Contains("solo General", temp.Text);
        Assert.DoesNotContain(fixture.Temp, list.Items.OfType<ApprovedRootRow>().Select(row => row.Path));
        list.SelectedItem = Assert.Single(model.Rows);
        await Dispatcher.Yield(DispatcherPriority.Background);
        var scroller = Assert.IsType<ScrollViewer>(view.FindName("Viewport"));
        var clip = Assert.IsType<ScrollContentPresenter>(scroller.Template.FindName("PART_ScrollContentPresenter", scroller));
        Assert.True(list.Focusable && list.IsTabStop);
        Assert.Equal("Carpetas guardadas", UIElementAutomationPeer.CreatePeerForElement(list)!.GetName());
        foreach (var (id, name, enabled) in new[]
        {
            ("ApprovedRootRefresh", "Actualizar carpetas aprobadas", true),
            ("ApprovedRootPick", "Elegir carpeta", true),
            ("ApprovedRootApprove", "Aprobar carpeta", false),
            ("ApprovedRootUse", "Usar en inspección", true),
            ("ApprovedRootRevoke", "Quitar aprobación", true)
        })
        {
            var button = Find<Button>(view, id);
            button.BringIntoView();
            view.UpdateLayout();
            var bounds = button.TransformToAncestor(clip).TransformBounds(new Rect(button.RenderSize));
            Assert.True(button.IsVisible && bounds.Width > 0 && bounds.Height > 0 && new Rect(clip.RenderSize).Contains(bounds));
            Assert.True(button.Focusable && button.IsTabStop);
            Assert.Equal(enabled, button.IsEnabled);
            Assert.Equal(name, UIElementAutomationPeer.CreatePeerForElement(button)!.GetName());
        }
        Assert.Equal(AutomationLiveSetting.Polite,
            AutomationProperties.GetLiveSetting(Assert.IsType<TextBlock>(view.FindName("StatusLine"))));
        view.DataContext = new object();
        Assert.False(model.UseCommand.CanExecute(null));
        await model.UseCommand.ExecuteAsync(null);
        Assert.Empty(inspection.Roots);
    });

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Children(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Children(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(child => Children(child).Prepend(child));

    private static void AssertRetired(InspectionViewModel model)
    {
        Assert.Empty(model.Roots);
        Assert.Empty(model.EffectiveScope);
        Assert.Empty(model.VisibleRows);
        Assert.Empty(model.ActionRows);
        Assert.Null(model.FocusedRow);
        Assert.Null(model.Diagnostics);
        Assert.False(model.AnalyzeCommand.CanExecute(null));
    }

    private static async Task SelectAndUse(ApprovedRootsViewModel model)
    {
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedRow = Assert.Single(model.Rows);
        Assert.True(model.UseCommand.CanExecute(null));
        await model.UseCommand.ExecuteAsync(null);
    }

    private static async Task ReviewAndAnalyze(InspectionViewModel inspection)
    {
        Assert.True(inspection.PrepareScopeCommand.CanExecute(null));
        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        Assert.Empty(inspection.VisibleRows);
        Assert.True(inspection.AnalyzeCommand.CanExecute(null));
        await inspection.AnalyzeCommand.ExecuteAsync(null);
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."),
            $"approved-root-{Guid.NewGuid():N}");
        private string Settings => Path.Combine(root, "DevAICleaner");
        internal string RegistryFile => Path.Combine(Settings, "approved-roots.json");
        internal string Temp => Path.Combine(root, "Temp");
        internal string TempFile => Path.Combine(Temp, "old.tmp");
        internal string Folder => Path.Combine(root, "Workspace");
        internal string File => Path.Combine(Folder, "artifact.txt");
        private readonly ScanProtectionContext protection;
        private readonly DetectionCatalogStore store;
        private readonly CatalogSnapshot catalog;

        internal Fixture()
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Temp);
            Directory.CreateDirectory(Folder);
            System.IO.File.WriteAllText(File, "fixture");
            System.IO.File.WriteAllText(TempFile, "synthetic temporary file");
            System.IO.File.SetLastWriteTimeUtc(TempFile, DateTime.UtcNow.AddDays(-3));
            protection = new(Temp, [Settings], Path.Combine(Settings, "settings.json"));
            store = new(Settings);
            var initial = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            var rule = DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "custom", "*.txt", 0, 5));
            catalog = Assert.IsType<CatalogSnapshot>(
                store.Save(initial, initial.Catalog.WithRules(initial.Catalog.Rules.Add(rule))).Snapshot);
        }

        private ApprovedRootRegistry Registry() => new(Settings, protection);

        internal InspectionViewModel CreateInspection(Action? onRead = null)
        {
            var scanner = new WindowsScanner(protection);
            var viewModel = new InspectionViewModel(new InspectionScanner(scanner), new NoPathActions(), manualScanner: scanner);
            var preferences = new InspectionPreferences(() => { onRead?.Invoke(); return store; });
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, catalog));
            viewModel.BindPreferences(preferences);
            preferences.Changed += viewModel.OnPreferencesChanged;
            return viewModel;
        }

        internal ApprovedRootsViewModel CreateSaved(InspectionViewModel inspection, Func<string?>? pick = null, Action? show = null) =>
            new(Registry, inspection, pick ?? (() => null), () => true, show ?? (() => { }));

        internal ApprovedRootsView CreateView(InspectionViewModel inspection) =>
            new(Registry, inspection, () => true, () => { }, () => null);

        internal void ReplaceFolder()
        {
            Directory.Move(Folder, Path.Combine(root, "Original"));
            Directory.CreateDirectory(Folder);
        }

        internal void ChangePreferences()
        {
            var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            Assert.NotNull(store.Save(current, current.Catalog.WithAdditionalProtectedPaths([Folder])).Snapshot);
        }

        internal void SaveFolder(string? path = null)
        {
            var registry = Registry();
            var current = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(current, path ?? Folder, ScanSettings.Default).Status);
        }

        internal void RevokeFolder()
        {
            var registry = Registry();
            var current = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Revoke(current, Assert.Single(current.Rows), ScanSettings.Default).Status);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    private sealed class NoPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException();
        public void OpenFolder(string folder) => throw new InvalidOperationException();
    }
}

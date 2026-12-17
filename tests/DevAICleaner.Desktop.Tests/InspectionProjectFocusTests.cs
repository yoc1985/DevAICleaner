using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed partial class InspectionProjectFocusTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task CanFocusEitherPeerAgainAfterAddingAnotherFolder(int firstIndex) => OnSta(async () =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            Assert.False(focus.IsDefault);
            Assert.Contains("sin eliminarlas", AutomationProperties.GetHelpText(focus));
            roots.SelectedIndex = firstIndex;
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
            var selected = (string)roots.SelectedItem;
            var peer = Assert.IsType<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(focus));
            Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(new[] { selected }, model.Roots);
            Assert.True(model.AddRoots([@"D:\three"]));
            host.UpdateLayout();
            roots.SelectedItem = selected;
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
            Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(new[] { selected }, model.Roots);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task PreparationRefusesFocusAndModeGuideUpdates() => OnSta(async () =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            model.Mode = CleanMode.General;
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            roots.SelectedIndex = 0;
            var duringPreparation = false;
            model.PropertyChanged += (_, e) =>
            {
                if (!duringPreparation && e.PropertyName == nameof(InspectionViewModel.EffectiveScope) &&
                    !model.PrepareScopeCommand.CanExecute(null))
                {
                    duringPreparation = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(2, model.Roots.Length);
                }
            };
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.True(duringPreparation);
            var guideChanged = false;
            model.PropertyChanged += (_, e) =>
                guideChanged |= e.PropertyName == nameof(InspectionViewModel.ModeGuide);
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
            focus.Command.Execute(null);
            Assert.True(guideChanged);
            Assert.Equal(CleanMode.AiDev, model.Mode);
            Assert.Contains("proyectos", model.ModeGuide);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task DriveScopeCannotFocusAndManualSelectionRestartsProvenance() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            model.SelectedProjectRoot = @"D:\one";
            model.ScopeKind = ManualScopeKind.Volumes;
            model.VolumeInput = @"D:\";
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Empty(model.Roots);
            Assert.False(model.AddRoots([@"D:\three"]));
            model.ScopeKind = ManualScopeKind.Folders;
            Assert.False(model.AddRoots([@"D:\"]));
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            model.SelectedProjectRoot = @"D:\one";
            Assert.True(model.FocusProjectCommand.CanExecute(null));
        }
        finally { host.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ReentrantScopeEditIsNotOverwrittenAndModeGuideIsNotStale() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            model.Mode = CleanMode.General;
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            roots.SelectedItem = @"D:\one";
            var changed = false;
            var guideChanged = false;
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(InspectionViewModel.ModeGuide))
                    guideChanged = true;
                if (!changed && e.PropertyName == nameof(InspectionViewModel.EffectiveScope))
                {
                    changed = true;
                    Assert.True(model.AddRoots([@"D:\three"]));
                }
            };
            model.FocusProjectCommand.Execute(null);
            Assert.True(changed);
            Assert.True(guideChanged);
            Assert.Equal(new[] { @"D:\one", @"D:\three" }, model.Roots);
            Assert.Equal(CleanMode.AiDev, model.Mode);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
        }
        finally { host.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task SavedRootMixedWithManualRootCannotBeFocused() => OnSta(async () =>
    {
        var root = NewFixture();
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var settings = Path.Combine(root, "settings");
        var protection = new ScanProtectionContext(temp, [settings], Path.Combine(settings, "settings.json"));
        var scanner = new WindowsScanner(protection);
        var store = new DetectionCatalogStore(settings);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        ApprovedRootRegistry Registry() => new(settings, protection);
        using var view = new InspectionView(scanner);
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            using var saved = new ApprovedRootsViewModel(Registry, model, () => project, () => true, () => { });
            await saved.RefreshCommand.ExecuteAsync(null);
            saved.PickCommand.Execute(null);
            await saved.ApproveCommand.ExecuteAsync(null);
            saved.SelectedRow = Assert.Single(saved.Rows);
            await saved.UseCommand.ExecuteAsync(null);
            Assert.Equal(new[] { project }, model.Roots);
            Assert.True(model.AddRoots([other]));
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            foreach (var path in new[] { project, other })
            {
                roots.SelectedItem = path;
                host.UpdateLayout();
                Assert.False(focus.IsEnabled);
                model.FocusProjectCommand.Execute(null);
                Assert.Equal(new[] { project, other }, model.Roots);
            }
            model.RemoveRoot(project);
            Assert.True(model.AddRoots([project]));
            roots.SelectedItem = project;
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task DiagnosticFolderMixedWithManualRootCannotBeFocused() => OnSta(async () =>
    {
        var root = NewFixture();
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var observed = Directory.CreateDirectory(Path.Combine(temp, "observed")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(temp, "other")).FullName;
        var file = Path.Combine(observed, "old.tmp");
        File.WriteAllText(file, "synthetic");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        using var view = new InspectionView(scanner);
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.Mode = CleanMode.General;
            model.ScopeKind = ManualScopeKind.Volumes;
            model.VolumeInput = Path.GetPathRoot(root)!;
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            model.SelectedDiagnosticGroup = Assert.Single(model.DiagnosticFolders, item => item.Folder == observed);
            Assert.True(model.ReviewFolderCommand.CanExecute(null));
            await model.ReviewFolderCommand.ExecuteAsync(null);
            Assert.Equal(new[] { observed }, model.Roots);
            Assert.True(model.AddRoots([other]));
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            foreach (var path in new[] { observed, other })
            {
                roots.SelectedItem = path;
                host.UpdateLayout();
                Assert.False(focus.IsEnabled);
                model.FocusProjectCommand.Execute(null);
                Assert.Equal(new[] { observed, other }, model.Roots);
            }
            Assert.Equal("synthetic", File.ReadAllText(file));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task CleanupReviewCannotBeInterruptedByFocus() => OnSta(async () =>
    {
        var root = NewFixture();
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(temp, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(temp, "second")).FullName;
        var file = Path.Combine(first, "old.tmp");
        File.WriteAllText(file, "synthetic");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        InspectionViewModel? model = null;
        var presented = false;
        var operation = new RefuseCleanup();
        using var view = new InspectionView(scanner, operation, null, _ =>
        {
            presented = true;
            Assert.NotNull(model);
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(new[] { first, second }, model.Roots);
            return false;
        });
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([first, second]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            model.FocusedRow = Assert.Single(model.VisibleRows, item => item.FullPath == file);
            model.ToggleFocusedCommand.Execute(null);
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            roots.SelectedItem = first;
            Assert.True(model.FocusProjectCommand.CanExecute(null));
            var sawSimulation = false;
            model.PropertyChanged += (_, e) =>
            {
                if (!sawSimulation && e.PropertyName == nameof(InspectionViewModel.SimulationText) &&
                    model.SimulationText.Contains("Revalidando"))
                {
                    sawSimulation = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(new[] { first, second }, model.Roots);
                }
            };
            await model.SimulateCommand.ExecuteAsync(null);
            Assert.True(sawSimulation);
            Assert.True(model.FocusProjectCommand.CanExecute(null));
            var sawOpening = false;
            model.PropertyChanged += (_, e) =>
            {
                if (!sawOpening && e.PropertyName == nameof(InspectionViewModel.StatusText) &&
                    model.StatusText.StartsWith("Verificando el elemento antes de abrir"))
                {
                    sawOpening = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(new[] { first, second }, model.Roots);
                    model.OpenFolderCommand.Cancel();
                }
            };
            Assert.True(model.OpenFolderCommand.CanExecute(null));
            await model.OpenFolderCommand.ExecuteAsync(null);
            Assert.True(sawOpening);
            Assert.True(model.FocusProjectCommand.CanExecute(null));
            Assert.True(model.RecycleCommand!.CanExecute(null));
            await model.RecycleCommand.ExecuteAsync(null);
            Assert.True(presented);
            Assert.Equal(0, operation.Executions);
            Assert.Equal("synthetic", File.ReadAllText(file));
            Assert.True(model.FocusProjectCommand.CanExecute(null));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task ProjectConfirmationBlocksFocusAfterAnotherRootIsAdded() => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        InspectionViewModel? model = null;
        var presentations = 0;
        var handoffs = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("No handoff."); }),
            testProjectFolderPresenter: _ =>
            {
                presentations++;
                Assert.NotNull(model);
                Assert.True(model.AddRoots([other]));
                model.SelectedProjectRoot = project;
                Assert.False(model.FocusProjectCommand.CanExecute(null));
                model.FocusProjectCommand.Execute(null);
                Assert.Equal(new[] { project, other }, model.Roots);
                return false;
            });
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            model.ReviewMarkedProjectFoldersCommand.Execute(null);
            Assert.True(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            await model.ReviewProjectFolderPermanentCommand.ExecuteAsync(null);
            Assert.Equal(1, presentations);
            Assert.Equal(0, handoffs);
            Assert.True(Directory.Exists(Path.Combine(project, "obj")));
            Assert.False(model.AnalyzeCommand.CanExecute(null));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task PendingCopyBlocksFocusWithoutUsingClipboard() => OnSta(async () =>
    {
        var root = NewFixture();
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(temp, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(temp, "second")).FullName;
        var file = Path.Combine(first, "old.tmp");
        File.WriteAllText(file, "synthetic");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var store = new DetectionCatalogStore(root);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = 0;
        var preferences = new InspectionPreferences(() =>
        {
            if (Volatile.Read(ref block) != 0)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Preference fixture did not release.");
            }
            return store;
        });
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var paths = new NoExternalPaths();
        using var model = new InspectionViewModel(new InspectionScanner(scanner), paths, manualScanner: scanner);
        model.BindPreferences(preferences);
        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([first, second]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        await model.AnalyzeCommand.ExecuteAsync(null);
        model.FocusedRow = Assert.Single(model.VisibleRows, item => item.FullPath == file);
        model.SelectedProjectRoot = first;
        Assert.True(model.FocusProjectCommand.CanExecute(null));
        Volatile.Write(ref block, 1);
        var copy = model.CopyFocusedCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(new[] { first, second }, model.Roots);
        }
        finally { release.Set(); }
        await copy;
        Assert.Equal(1, paths.Copies);
        Assert.True(model.FocusProjectCommand.CanExecute(null));
        Assert.Equal("synthetic", File.ReadAllText(file));
    });

    private sealed class NoExternalPaths : IInspectionPathActions
    {
        internal int Copies { get; private set; }
        public void Copy(string path) => Copies++;
        public void OpenFolder(string folder) => throw new InvalidOperationException("No Explorer.");
    }

    private sealed class RefuseCleanup : IManualCleanupOperation
    {
        internal int Executions { get; private set; }
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => null;
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission)
        {
            Executions++;
            throw new InvalidOperationException("No cleanup handoff is allowed.");
        }
    }

    private static string NewFixture() => Directory.CreateDirectory(Path.Combine(
        Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")!,
        Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task SelectedRootCanBeFocusedWithoutStartingAnalysis()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    using var view = new InspectionView(new WindowsScanner());
                    var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
                    try
                    {
                        host.Show();
                        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
                        Assert.True(model.AddRoots([@"D:\synthetic-one", @"D:\synthetic-two"]));
                        model.Mode = CleanMode.General;
                        host.UpdateLayout();
                        var roots = Find<ListBox>(view, "InspectionRoots");
                        var focus = Find<Button>(view, "InspectionFocusProject");
                        Assert.False(focus.IsEnabled);
                        roots.SelectedIndex = 1;
                        host.UpdateLayout();
                        Assert.True(focus.IsEnabled);
                        Assert.False(focus.IsDefault);
                        focus.Command.Execute(focus.CommandParameter);
                        Assert.Equal(new[] { @"D:\synthetic-two" }, model.Roots);
                        Assert.Equal(CleanMode.AiDev, model.Mode);
                        Assert.False(model.AnalyzeCommand.CanExecute(null));
                        Assert.Empty(model.EffectiveScope);
                    }
                    finally { host.Close(); }
                    completion.SetResult();
                }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public Task FreshSingleRootReviewDoesNotReuseMultiRootFindings() => OnSta(async () =>
    {
        var (root, first, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var (_, second, _) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var firstObj = Path.Combine(first, "obj");
        var secondObj = Path.Combine(second, "obj");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var presentations = 0;
        var handoffs = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException(); }),
            testProjectFolderPresenter: _ => { presentations++; return false; });
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            Assert.True(model.AddRoots([first, second]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            roots.SelectedItem = second;
            var sawScanning = false;
            model.PropertyChanged += (_, args) =>
            {
                if (!sawScanning && args.PropertyName == nameof(InspectionViewModel.IsScanning) && model.IsScanning)
                {
                    sawScanning = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(2, model.Roots.Length);
                }
            };
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.True(sawScanning);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            model.ReviewMarkedProjectFoldersCommand.Execute(null);
            Assert.NotNull(model.ProjectFolderPreview);
            host.UpdateLayout();
            roots.SelectedItem = second;
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
            focus.Command.Execute(focus.CommandParameter);
            Assert.Equal(new[] { second }, model.Roots);
            Assert.Empty(model.EffectiveScope);
            Assert.Null(model.ProjectFolderPreview);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.False(model.ReviewMarkedProjectFoldersCommand.CanExecute(null));
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            Assert.Equal(0, presentations);
            Assert.Equal(0, handoffs);

            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Equal(new[] { second }, model.EffectiveScope);
            Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
            Assert.False(model.ReviewMarkedProjectFoldersCommand.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            model.ReviewMarkedProjectFoldersCommand.Execute(null);
            var preview = Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview);
            Assert.Equal(new[] { secondObj }, preview.Paths);
            Assert.True(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            Assert.True(Directory.Exists(firstObj));
            Assert.True(Directory.Exists(secondObj));
            Assert.Equal(0, presentations);
            Assert.Equal(0, handoffs);
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task OmittedRootCannotProduceAuthorityAndFocusRequiresNewScan() => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var missing = Path.Combine(root, "missing");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => throw new InvalidOperationException("No handoff.")),
            testProjectFolderPresenter: _ => throw new InvalidOperationException("No confirmation."));
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            Assert.True(model.AddRoots([project, missing]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Contains(model.EffectiveScope, value => value.Contains("omitida"));
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            roots.SelectedItem = project;
            var focus = Find<Button>(view, "InspectionFocusProject");
            host.UpdateLayout();
            Assert.True(focus.IsEnabled);
            focus.Command.Execute(null);
            Assert.Empty(model.EffectiveScope);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            var cancelled = false;
            model.PropertyChanged += (_, e) =>
            {
                if (!cancelled && e.PropertyName == nameof(InspectionViewModel.IsScanning) && model.IsScanning)
                {
                    cancelled = true;
                    model.CancelScanCommand.Execute(null);
                }
            };
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.True(cancelled);
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            Assert.Null(model.ProjectFolderPreview);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            model.ReviewMarkedProjectFoldersCommand.Execute(null);
            Assert.Equal(new[] { Path.Combine(project, "obj") },
                Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).Paths);
            Assert.True(Directory.Exists(Path.Combine(project, "obj")));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task MissingAndStaleSelectionCannotFocusAndRemoveRemainsUnchanged() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false };
        try
        {
            host.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two", @"D:\three"]));
            host.UpdateLayout();
            var roots = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            Assert.False(focus.IsEnabled);
            model.SelectedProjectRoot = @"D:\not-selected";
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(3, model.Roots.Length);
            model.SelectedProjectRoot = @"D:\one\nested";
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(3, model.Roots.Length);
            roots.SelectedItem = @"D:\two";
            host.UpdateLayout();
            var remove = Find<Button>(view, "InspectionRemoveRoot");
            Assert.True(remove.IsEnabled);
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(new[] { @"D:\one", @"D:\three" }, model.Roots);
            Assert.False(model.FocusProjectCommand.CanExecute(null));
        }
        finally { host.Close(); }
        return Task.CompletedTask;
    });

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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(90));
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Elements(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Elements(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index))
            .SelectMany(child => Elements(child).Prepend(child));
}

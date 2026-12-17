using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed partial class InspectionProjectFocusTests
{
    [Fact]
    public Task ReentrantDriveSwitchStaysAuthoritative() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var window = new Window { Content = view, ShowInTaskbar = false };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            model.Mode = CleanMode.General;
            window.UpdateLayout();
            Find<ListBox>(view, "InspectionRoots").SelectedItem = @"D:\two";
            bool switched = false, notified = false;
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(InspectionViewModel.ModeGuide)) notified = true;
                if (!switched && e.PropertyName == nameof(InspectionViewModel.EffectiveScope))
                {
                    switched = true;
                    model.ScopeKind = ManualScopeKind.Volumes;
                }
            };
            model.FocusProjectCommand.Execute(null);
            Assert.True(switched);
            Assert.True(notified);
            Assert.Equal(ManualScopeKind.Volumes, model.ScopeKind);
            Assert.Empty(model.Roots);
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            Assert.False(model.AnalyzeCommand.CanExecute(null));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task FocusOtherPeerAfterAddingThirdRejectsStaleAndRequiresPreparation() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var window = new Window { Content = view, ShowInTaskbar = false };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two"]));
            window.UpdateLayout();
            var list = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            list.SelectedItem = @"D:\two";
            window.UpdateLayout();
            Assert.True(focus.IsEnabled);
            focus.Command.Execute(null);
            Assert.Equal(new[] { @"D:\two" }, model.Roots);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.True(model.AddRoots([@"D:\three"]));
            window.UpdateLayout();
            model.SelectedProjectRoot = @"D:\one";
            Assert.False(model.FocusProjectCommand.CanExecute(null));
            model.FocusProjectCommand.Execute(null);
            Assert.Equal(new[] { @"D:\two", @"D:\three" }, model.Roots);
            list.SelectedItem = @"D:\three";
            window.UpdateLayout();
            Assert.True(focus.IsEnabled);
            focus.Command.Execute(null);
            Assert.Equal(new[] { @"D:\three" }, model.Roots);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.Null(model.ProjectFolderPreview);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoveSelectedPeerPreservesOtherRoots() => OnSta(() =>
    {
        using var view = new InspectionView(new WindowsScanner());
        var window = new Window { Content = view, ShowInTaskbar = false };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            Assert.True(model.AddRoots([@"D:\one", @"D:\two", @"D:\three"]));
            window.UpdateLayout();
            var list = Find<ListBox>(view, "InspectionRoots");
            list.SelectedItem = @"D:\two";
            window.UpdateLayout();
            var remove = Find<Button>(view, "InspectionRemoveRoot");
            Assert.True(remove.IsEnabled);
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { @"D:\one", @"D:\three" }, model.Roots);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task PopulatedMarksCannotSurviveRepeatedFocusAndFreshProjectAnalysis() => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var first = Directory.CreateDirectory(Path.Combine(temp, "first")).FullName;
        var third = Directory.CreateDirectory(Path.Combine(temp, "third")).FullName;
        var file = Path.Combine(first, "old.tmp");
        File.WriteAllText(file, "independent fixture");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-4));
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var presentations = 0;
        var handoffs = 0;
        var findCalls = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(async (plan, token) =>
                {
                    findCalls++;
                    return await scanner.InspectDotnetCleanupFoldersAsync(plan, token);
                }, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("Unexpected handoff"); }),
            testProjectFolderPresenter: _ => { presentations++; return false; });
        var window = new Window { Content = view, Width = 860, Height = 620, ShowInTaskbar = false };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([first, third]));
            window.UpdateLayout();
            var list = Find<ListBox>(view, "InspectionRoots");
            var button = Find<Button>(view, "InspectionFocusProject");
            list.SelectedItem = third;
            var busyPrepare = false;
            var busyScan = false;
            model.PropertyChanged += (_, e) =>
            {
                if (!busyPrepare && e.PropertyName == nameof(model.EffectiveScope) &&
                    !model.PrepareScopeCommand.CanExecute(null))
                {
                    busyPrepare = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(new[] { first, third }, model.Roots);
                }
                if (!busyScan && e.PropertyName == nameof(model.IsScanning) && model.IsScanning)
                {
                    busyScan = true;
                    Assert.False(model.FocusProjectCommand.CanExecute(null));
                    model.FocusProjectCommand.Execute(null);
                    Assert.Equal(new[] { first, third }, model.Roots);
                }
            };
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.True(busyPrepare);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.True(busyScan);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            var row = Assert.Single(model.VisibleRows, item => item.FullPath == file);
            model.FocusedRow = row;
            Assert.True(model.ToggleFocusedCommand.CanExecute(null));
            model.ToggleFocusedCommand.Execute(null);
            Assert.Equal(1, model.SelectionCount);
            Assert.True(row.IsMarked);
            Assert.Same(row, Assert.Single(model.ActionRows));
            window.UpdateLayout();
            list.SelectedItem = third;
            window.UpdateLayout();
            Assert.True(button.IsEnabled);
            button.Command.Execute(null);
            Assert.Equal(new[] { third }, model.Roots);
            Assert.Equal(0, model.SelectionCount);
            Assert.Null(model.FocusedRow);
            Assert.Empty(model.ActionRows);
            Assert.Empty(model.VisibleRows);
            Assert.Empty(model.EffectiveScope);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.False(model.ReviewMarkedProjectFoldersCommand.CanExecute(null));
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            Assert.Equal(0, findCalls);
            Assert.Equal(0, presentations);
            Assert.Equal(0, handoffs);
            Assert.True(model.AddRoots([project]));
            window.UpdateLayout();
            list.SelectedItem = project;
            window.UpdateLayout();
            Assert.True(button.IsEnabled);
            button.Command.Execute(null);
            Assert.Equal(new[] { project }, model.Roots);
            Assert.Equal(0, model.SelectionCount);
            Assert.False(model.AnalyzeCommand.CanExecute(null));
            Assert.Equal(0, findCalls);
            Assert.Equal(0, presentations);
            Assert.Equal(0, handoffs);
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Equal(project, Assert.Single(model.EffectiveScope));
            Assert.True(model.AnalyzeCommand.CanExecute(null));
            Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            Assert.Equal(0, findCalls);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            Assert.Equal(1, findCalls);
            Assert.DoesNotContain(model.VisibleRows, item => item.FullPath == file);
            Assert.Equal(0, model.SelectionCount);
            model.ReviewMarkedProjectFoldersCommand.Execute(null);
            Assert.Equal(Path.Combine(project, "obj"),
                Assert.Single(Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).Paths));
            Assert.Equal(0, presentations);
            Assert.Equal(0, handoffs);
            Assert.Equal("independent fixture", File.ReadAllText(file));
            Assert.True(Directory.Exists(third));
            Assert.True(Directory.Exists(Path.Combine(project, "obj")));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SavedRootRemainsNonManualWhenAnotherRootIsPicked() => OnSta(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")!;
        var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        var savedPath = Directory.CreateDirectory(Path.Combine(root, "saved")).FullName;
        var picked = Directory.CreateDirectory(Path.Combine(root, "picked")).FullName;
        var settings = Path.Combine(root, "settings");
        var protection = new ScanProtectionContext(temp, [settings], Path.Combine(settings, "settings.json"));
        var store = new DetectionCatalogStore(settings);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        ApprovedRootRegistry Registry() => new(settings, protection);
        using var view = new InspectionView(new WindowsScanner(protection));
        var window = new Window { Content = view, Width = 860, Height = 620, ShowInTaskbar = false };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            using var saved = new ApprovedRootsViewModel(Registry, model, () => savedPath, () => true, () => { });
            await saved.RefreshCommand.ExecuteAsync(null);
            saved.PickCommand.Execute(null);
            await saved.ApproveCommand.ExecuteAsync(null);
            saved.SelectedRow = Assert.Single(saved.Rows);
            await saved.UseCommand.ExecuteAsync(null);
            Assert.Equal(new[] { savedPath }, model.Roots);
            Assert.True(model.AddRoots([picked]));
            window.UpdateLayout();
            var list = Find<ListBox>(view, "InspectionRoots");
            var focus = Find<Button>(view, "InspectionFocusProject");
            foreach (var item in new[] { savedPath, picked })
            {
                list.SelectedItem = item;
                window.UpdateLayout();
                Assert.False(focus.IsEnabled);
                model.FocusProjectCommand.Execute(null);
                Assert.Equal(new[] { savedPath, picked }, model.Roots);
            }
        }
        finally { window.Close(); }
    });
}

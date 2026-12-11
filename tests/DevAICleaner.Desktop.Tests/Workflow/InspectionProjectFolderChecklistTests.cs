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
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class InspectionProjectFolderChecklistTests
{
    [Theory]
    [InlineData("initial")]
    [InlineData("same-leaf")]
    [InlineData("uncheck-review")]
    [InlineData("zero")]
    [InlineData("mark-only")]
    [InlineData("rescan")]
    [InlineData("multi-preview")]
    public Task ScanChecklistReviewsOnlyTheMarks(string scenario) => OnSta(async () =>
    {
        var (root, first, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var second = scenario is "same-leaf" or "uncheck-review" or "multi-preview"
            ? (await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false)).Project : null;
        var kept = Path.Combine(first, "obj");
        var other = second is not null ? Path.Combine(second, "obj") : null;
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var confirmations = 0;
        var handoffs = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("Preview must not dispatch an action."); }),
            testProjectFolderPresenter: _ => { confirmations++; return false; });
        using var source = new HwndSource(new HwndSourceParameters("Folder checklist test")
        {
            WindowStyle = 0, Width = 858, Height = 623
        });
        source.RootVisual = view;
        Layout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.BindPreferences(preferences);
        model.SetProjectFolderViewAttached(true);
        Assert.True(model.AddRoots(second is null ? [first] : [first, second]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Layout();

        var checklist = Find<ItemsControl>("InspectionProjectFolderChecklist");
        var review = Find<Button>("InspectionReviewMarkedProjectFolders");
        var permanent = Find<Button>("InspectionReviewProjectFolderPermanent");
        var paths = Find<TextBox>("InspectionMarkedProjectFolderPaths");
        var availability = Find<TextBlock>("InspectionMarkedProjectFolderAvailability");
        var firstBox = Box(kept);
        switch (scenario)
        {
            case "initial":
                Assert.True(firstBox.IsChecked);
                Assert.Equal(kept, Assert.IsType<TextBlock>(firstBox.Content).Text);
                Assert.True(review.IsEnabled);
                Assert.False(permanent.IsEnabled);
                Assert.True(paths.IsReadOnly);
                firstBox.BringIntoView();
                Layout();
                var pane = Find<ScrollViewer>("InspectionControls");
                var clip = Assert.IsType<ScrollContentPresenter>(pane.Template.FindName("PART_ScrollContentPresenter", pane));
                Assert.True(new Rect(clip.RenderSize).Contains(
                    firstBox.TransformToAncestor(clip).TransformBounds(new Rect(firstBox.RenderSize))));
                break;
            case "same-leaf":
                Assert.Equal(2, checklist.Items.Count);
                Assert.Equal(new[] { first, second! }.Order(StringComparer.OrdinalIgnoreCase),
                    Elements(checklist).OfType<TextBlock>()
                        .Where(x => AutomationProperties.GetAutomationId(x) == "InspectionProjectFolderParent").Select(x => x.Text));
                Assert.True(firstBox.IsChecked);
                var secondBox = Box(other!);
                Assert.True(secondBox.IsChecked);
                Assert.Equal(other, Assert.IsType<TextBlock>(secondBox.Content).Text);
                break;
            case "uncheck-review":
                Toggle(Box(other!));
                model.Search = "no matching file";
                model.SortBytes(ascending: false);
                view.DataContext = null;
                view.DataContext = model;
                model.SetProjectFolderViewAttached(true);
                Layout();
                Assert.False(Box(other!).IsChecked);
                Assert.True(Box(kept).IsChecked);
                Execute(review);
                Assert.Equal(kept, paths.Text);
                Assert.False(permanent.IsEnabled); // Multiple roots did not grant single-folder evidence.
                Execute(permanent);
                break;
            case "zero":
                Execute(review);
                Assert.Equal(kept, paths.Text);
                Toggle(firstBox);
                Assert.False(review.IsEnabled);
                Assert.False(permanent.IsEnabled);
                Execute(review);
                Assert.Empty(paths.Text);
                break;
            case "mark-only":
                Toggle(firstBox);
                Toggle(firstBox);
                Assert.True(review.IsEnabled);
                Assert.False(permanent.IsEnabled);
                Assert.Empty(paths.Text);
                break;
            case "rescan":
                var stale = Assert.IsType<InspectionProjectFolderRow>(firstBox.DataContext);
                Execute(review);
                Assert.Equal(kept, paths.Text);
                Toggle(firstBox);
                var next = model.AnalyzeCommand.ExecuteAsync(null);
                Assert.Empty(checklist.Items);
                Assert.False(review.IsEnabled);
                Assert.Empty(paths.Text);
                await next;
                Layout();
                Assert.NotSame(firstBox, Box(kept));
                Assert.True(Box(kept).IsChecked);
                Assert.True(review.IsEnabled);
                Assert.Empty(paths.Text);
                Assert.False(permanent.IsEnabled);
                Execute(review);
                stale.IsChecked = true;
                Assert.Equal(kept, paths.Text);
                break;
            case "multi-preview":
                Execute(review);
                Assert.Equal(new[] { kept, other! }.Order(StringComparer.OrdinalIgnoreCase),
                    paths.Text.ReplaceLineEndings("\n").Split('\n'));
                Assert.Contains("No se pueden ejecutar acciones sobre varias carpetas", availability.Text);
                Assert.Contains("papelera", availability.Text, StringComparison.OrdinalIgnoreCase);
                Assert.False(permanent.IsEnabled);
                Execute(permanent);
                break;
        }
        Assert.Equal(0, confirmations);
        Assert.Equal(0, handoffs);
        Assert.True(Directory.Exists(kept));
        if (other is not null)
            Assert.True(Directory.Exists(other));

        void Layout()
        {
            var viewport = new Rect(0, 0, 858, 623);
            view.Measure(viewport.Size);
            view.Arrange(viewport);
            view.UpdateLayout();
        }

        CheckBox Box(string path) => Assert.Single(Elements(checklist!).OfType<CheckBox>(),
            item => AutomationProperties.GetName(item) == path);

        T Find<T>(string id) where T : FrameworkElement => Assert.Single(Elements(view).OfType<T>(),
            item => AutomationProperties.GetAutomationId(item) == id);
    });

    [Theory]
    [InlineData("npm-only")]
    [InlineData("mixed")]
    [InlineData("same-leaf")]
    public Task ReviewedNpmMarksAreExactAndInspectionOnly(string scenario) => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        var second = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        using var npm = new InspectionDiagnosticsTests.NpmFixture(scenario == "npm-only" ? second : project, edited: false);
        var neighbor = Directory.CreateDirectory(Path.Combine(root, "neighbor")).FullName;
        var sibling = Path.Combine(neighbor, "keep.txt");
        var obj = Path.Combine(project, "obj");
        File.WriteAllText(sibling, "Unselected neighbor");
        var before = npm.ReadFiles();
        var objBefore = Directory.GetFiles(obj).Order(StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray();
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        List<string> confirmations = [];
        var handoffs = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("No deletion handoff is allowed."); }),
            testProjectFolderPresenter: confirmation => { confirmations.Add(confirmation.FullPath); return false; });
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            var initialRoot = Path.GetDirectoryName(npm.Modules)!;
            Assert.True(model.AddRoots([initialRoot]));
            await Analyze();

            var checklist = Find<ItemsControl>("InspectionProjectFolderChecklist");
            var review = Find<Button>("InspectionReviewMarkedProjectFolders");
            var permanent = Find<Button>("InspectionReviewProjectFolderPermanent");
            var recycle = Elements(view).OfType<Button>().SingleOrDefault(
                item => AutomationProperties.GetAutomationId(item) == "InspectionReviewProjectFolderRecycle");
            var paths = Find<TextBox>("InspectionMarkedProjectFolderPaths");
            var availability = Find<TextBlock>("InspectionMarkedProjectFolderAvailability");
            var box = Box(npm.Modules);
            Assert.True(box.IsChecked);
            Assert.Equal(npm.Modules, Assert.IsType<TextBlock>(box.Content).Text);
            Assert.Equal(initialRoot, Find<TextBlock>("InspectionProjectFolderParent").Text);
            Assert.True(review.IsEnabled);
            Assert.Empty(paths.Text);
            Assert.False(permanent.IsEnabled);
            Assert.False(model.SimulateCommand.CanExecute(null));
            Assert.Empty(model.ActionRows);

            Execute(review);
            Assert.True(paths.IsReadOnly);
            Assert.Equal(scenario == "npm-only" ? [npm.Modules] : new[] { npm.Modules, obj }.Order(StringComparer.Ordinal),
                paths.Text.ReplaceLineEndings("\n").Split('\n'));
            Assert.Contains(npm.Modules, availability.Text);
            Assert.Contains("solo inspección", availability.Text, StringComparison.OrdinalIgnoreCase);
            await RejectActions();

            Toggle(box);
            Assert.Empty(paths.Text);
            Assert.False(permanent.IsEnabled);
            if (scenario == "npm-only")
            {
                Assert.False(review.IsEnabled);
                Execute(review);
                Assert.Empty(paths.Text);
                await RejectActions();
            }
            else if (scenario == "mixed")
            {
                Assert.True(Box(obj).IsChecked);
                Assert.True(review.IsEnabled);
                Execute(review);
                Assert.Equal(obj, paths.Text);
                Assert.True(permanent.IsEnabled);
                await model.ReviewProjectFolderPermanentCommand.ExecuteAsync(null);
                Assert.Equal([obj], confirmations);
            }
            else
            {
                var nested = Directory.CreateDirectory(Path.Combine(second, "nested-project")).FullName;
                using var anotherNpm = new InspectionDiagnosticsTests.NpmFixture(nested, edited: false);
                var anotherBefore = anotherNpm.ReadFiles();
                var inspectedPendingChecklist = false;
                var reviewOfferedBeforeNpm = false;
                model.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName != nameof(model.ProjectFolderGroups))
                        return;
                    var staged = model.ProjectFolderGroups.SelectMany(group => group.Folders).ToArray();
                    if (!staged.Any(row => row.FullPath == obj) || staged.Any(row => row.IsNpm))
                        return;
                    inspectedPendingChecklist = true;
                    reviewOfferedBeforeNpm |= model.ReviewMarkedProjectFoldersCommand.CanExecute(null);
                };
                Assert.True(model.AddRoots([second]));
                await Analyze();
                Assert.True(inspectedPendingChecklist);
                Assert.False(reviewOfferedBeforeNpm);
                Assert.True(Box(npm.Modules).IsChecked);
                Assert.True(Box(anotherNpm.Modules).IsChecked);
                Assert.Equal(new[] { initialRoot, nested }.Order(StringComparer.OrdinalIgnoreCase),
                    Elements(checklist).OfType<TextBlock>()
                        .Where(item => AutomationProperties.GetAutomationId(item) == "InspectionProjectFolderParent")
                        .Select(item => item.Text));
                Assert.Equal(new[] { npm.Modules, anotherNpm.Modules }.Order(StringComparer.OrdinalIgnoreCase),
                    Assert.IsType<InspectionDiagnosis>(model.Diagnostics).NpmPaths);
                Execute(review);
                Assert.Equal(new[] { npm.Modules, anotherNpm.Modules, obj }.Order(StringComparer.OrdinalIgnoreCase),
                    paths.Text.ReplaceLineEndings("\n").Split('\n'));
                await RejectActions();
                Toggle(Box(npm.Modules));
                Toggle(Box(obj));
                Execute(review);
                Assert.Equal(anotherNpm.Modules, paths.Text);
                await RejectActions();

                model.RemoveRoot(initialRoot);
                await Analyze();
                Assert.Equal(nested, Find<TextBlock>("InspectionProjectFolderParent").Text);
                Assert.True(Box(anotherNpm.Modules).IsChecked);
                Assert.DoesNotContain(Elements(checklist).OfType<CheckBox>(),
                    item => AutomationProperties.GetName(item) == npm.Modules);
                Execute(review);
                Assert.Equal(anotherNpm.Modules, paths.Text);
                await RejectActions();
                Assert.Equal(anotherBefore, anotherNpm.ReadFiles());
            }
            Assert.Equal(0, handoffs);
            Assert.Equal(before, npm.ReadFiles());
            Assert.Equal("Unselected neighbor", File.ReadAllText(sibling));
            var remainingObj = Directory.GetFiles(obj).Order(StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray();
            Assert.Equal(objBefore.Length, remainingObj.Length);
            for (var index = 0; index < objBefore.Length; index++)
                Assert.Equal(objBefore[index], remainingObj[index]);

            async Task Analyze()
            {
                await model.PrepareScopeCommand.ExecuteAsync(null);
                Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
                await model.AnalyzeCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                Assert.StartsWith("Análisis completo.", model.StatusText);
            }

            async Task RejectActions()
            {
                Assert.False(permanent.IsEnabled);
                await model.ReviewProjectFolderPermanentCommand.ExecuteAsync(null);
                if (recycle is not null)
                {
                    Assert.False(recycle.IsEnabled);
                    Execute(recycle);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                Assert.Empty(confirmations);
                Assert.Equal(0, handoffs);
                Assert.Empty(model.ActionRows);
            }

            CheckBox Box(string path) => Assert.Single(Elements(checklist).OfType<CheckBox>(),
                item => AutomationProperties.GetName(item) == path);
        }
        finally { host.Close(); }

        T Find<T>(string id) where T : FrameworkElement => Assert.Single(Elements(view).OfType<T>(),
            item => AutomationProperties.GetAutomationId(item) == id);
    });

    private static void Execute(Button button) => Assert.IsAssignableFrom<ICommand>(button.Command).Execute(null);

    private static void Toggle(CheckBox box)
    {
        var peer = Assert.IsType<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(box));
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle)).Toggle();
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index))
            .SelectMany(child => Elements(child).Prepend(child));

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

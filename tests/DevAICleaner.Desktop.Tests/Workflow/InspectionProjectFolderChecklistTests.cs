using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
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
                var simulate = Find<Button>("InspectionSimulateMarkedProjectFolders");
                Assert.False(simulate.IsEnabled);
                Assert.Contains("solo proyecto", AutomationProperties.GetHelpText(simulate));
                await Assert.IsType<AsyncRelayCommand>(simulate.Command).ExecuteAsync(null);
                Assert.Empty(Find<TextBox>("InspectionProjectFolderSimulationResults").Text);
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
            var simulate = Find<Button>("InspectionSimulateMarkedProjectFolders");
            Assert.False(simulate.IsEnabled);
            Assert.Contains("solo inspección", AutomationProperties.GetHelpText(simulate));
            await Assert.IsType<AsyncRelayCommand>(simulate.Command).ExecuteAsync(null);
            Assert.Empty(Find<TextBox>("InspectionProjectFolderSimulationResults").Text);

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
                Assert.True(simulate.IsEnabled);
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

    [Theory]
    [InlineData("settled")]
    [InlineData("cancel")]
    [InlineData("retire")]
    public Task NpmPublicationRevokesAnActionableDotnetReview(string scenario) => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        using var npm = new InspectionDiagnosticsTests.NpmFixture(project, edited: false);
        var obj = Path.Combine(project, "obj");
        var neighbor = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "neighbor")).FullName, "keep.txt");
        File.WriteAllText(neighbor, "Unselected neighbor.\r\n");
        var before = SealFiles(project, neighbor);
        var (scanner, preferences) = CreateInspection(root, temp);
        List<(string Path, string Action)> presented = [];
        var handoffs = 0;
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("No deletion handoff is allowed."); }),
            testProjectFolderPresenter: item => { presented.Add((item.FullPath, item.ActionText)); return false; });
        var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            await Layout();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Equal(new[] { project }, model.EffectiveScope);
            Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);

            var review = model.ReviewMarkedProjectFoldersCommand;
            var permanent = model.ReviewProjectFolderPermanentCommand;
            var cancel = model.CancelScanCommand;
            InspectionProjectFolderPreview? superseded = null;
            var sawPending = false;
            var markedAtPublication = false;
            var didCancel = false;
            List<Task> refusedRequests = [];
            model.PropertyChanged += ObserveNpmPublication;
            try { await model.AnalyzeCommand.ExecuteAsync(null); }
            finally { model.PropertyChanged -= ObserveNpmPublication; }

            Assert.True(sawPending);
            Assert.True(markedAtPublication);
            await Task.WhenAll(refusedRequests);
            AssertNoAction();
            Assert.False(model.IsScanning);
            Assert.False(cancel.CanExecute(null));
            Assert.StartsWith("Análisis completo.", model.StatusText);
            Assert.Equal(scenario == "cancel", didCancel);
            Assert.Null(model.ProjectFolderPreview);
            await RefuseDirect();
            await Layout();

            var checklist = FindControl<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var reviewButton = FindControl<Button>(view, "InspectionReviewMarkedProjectFolders");
            var permanentButton = FindControl<Button>(view, "InspectionReviewProjectFolderPermanent");
            var paths = FindControl<TextBox>(view, "InspectionMarkedProjectFolderPaths");
            var availability = FindControl<TextBlock>(view, "InspectionMarkedProjectFolderAvailability");
            var dotnet = Box(obj);
            Assert.True(dotnet.IsChecked);
            if (scenario == "cancel")
                AssertOnlyDotnetRemains();
            else
            {
                Assert.Equal(npm.Modules, model.NpmProjectPath);
                Assert.Equal(project, FindControl<TextBlock>(checklist, "InspectionProjectFolderParent").Text);
                var npmBox = Box(npm.Modules);
                Assert.True(npmBox.IsChecked);
                Assert.Equal(npm.Modules, Assert.IsType<TextBlock>(npmBox.Content).Text);
                Assert.Contains("Solo inspección", AutomationProperties.GetHelpText(npmBox));
                var row = Assert.IsAssignableFrom<FrameworkElement>(npmBox.Parent);
                var notice = FindControl<TextBlock>(row, "InspectionNpmFolderNotice");
                Assert.True(notice.IsVisible);
                Assert.Contains("Solo inspección", notice.Text);

                Review(npm.Modules, obj);
                Assert.Contains(npm.Modules, availability.Text);
                Assert.Contains("ninguna carpeta marcada", availability.Text);
                await RefuseDirect();

                Toggle(dotnet);
                Assert.Null(model.ProjectFolderPreview);
                Review(npm.Modules);
                await RefuseDirect();
                Toggle(dotnet);
                Toggle(npmBox);
                Review(obj);
                superseded = Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview);
                Assert.True(permanentButton.IsEnabled);
                if (scenario == "retire")
                {
                    view.DataContext = null;
                    Assert.Null(model.ProjectFolderPreview);
                    await RefuseDirect();
                    view.DataContext = model;
                    await Layout();
                    AssertOnlyDotnetRemains();
                }
                else
                {
                    Toggle(npmBox);
                    Assert.Null(model.ProjectFolderPreview);
                    await RefuseDirect();
                    Toggle(npmBox);
                }
                Assert.Null(model.ProjectFolderPreview);
                await RefuseDirect();
            }

            // Cancel/retire affects npm only. The settled .NET result can be reviewed
            // again, but the prior selection cannot authorize or even present an action.
            Review(obj);
            if (superseded is not null) Assert.NotSame(superseded, model.ProjectFolderPreview);
            Assert.True(permanentButton.IsEnabled);
            await permanent.ExecuteAsync(null);
            Assert.Equal(0, handoffs);
            Assert.Empty(model.ActionRows);
            Assert.Equal(before, SealFiles(project, neighbor));
            Assert.True(presented.SequenceEqual([(obj, "Eliminar permanentemente")]),
                $"Presented: {string.Join(", ", presented)}; report: {model.ProjectFolderActionReport}");
            Assert.StartsWith(obj + "\nNo se confirmó la eliminación", model.ProjectFolderActionReport);

            void ObserveNpmPublication(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(model.ProjectFolderGroups)) return;
                var rows = model.ProjectFolderGroups.SelectMany(group => group.Folders).ToArray();
                if (rows.Length == 1 && rows[0].FullPath == obj)
                {
                    sawPending = true;
                    Assert.False(review.CanExecute(null));
                    Assert.False(permanent.CanExecute(null));
                    review.Execute(null);
                    Assert.Null(model.ProjectFolderPreview);
                    refusedRequests.Add(permanent.ExecuteAsync(null));
                }
                if (rows.SingleOrDefault(row => row.FullPath == npm.Modules) is not { } npmRow) return;
                model.PropertyChanged -= ObserveNpmPublication;
                markedAtPublication = npmRow.IsChecked;
                Assert.Null(model.ProjectFolderPreview);
                Assert.False(permanent.CanExecute(null));
                refusedRequests.Add(permanent.ExecuteAsync(null));
                if (scenario == "cancel" && cancel.CanExecute(null))
                {
                    didCancel = true;
                    cancel.Execute(null);
                }
            }

            void AssertOnlyDotnetRemains()
            {
                Assert.Null(model.NpmProjectPath);
                var remaining = Assert.Single(Elements(checklist).OfType<CheckBox>());
                Assert.Equal(obj, AutomationProperties.GetName(remaining));
                Assert.True(remaining.IsChecked);
            }

            async Task RefuseDirect()
            {
                Assert.False(permanent.CanExecute(null));
                await permanent.ExecuteAsync(null);
                AssertNoAction();
            }

            void AssertNoAction()
            {
                Assert.Null(model.ProjectFolderActionReport);
                Assert.Empty(presented);
                Assert.Equal(0, handoffs);
                Assert.Empty(model.ActionRows);
                Assert.Equal(before, SealFiles(project, neighbor));
            }

            void Review(params string[] expected)
            {
                Assert.True(reviewButton.IsEnabled);
                Execute(reviewButton);
                Assert.True(paths.IsReadOnly);
                Assert.Equal(expected, paths.Text.ReplaceLineEndings("\n").Split('\n'));
            }

            CheckBox Box(string path) => Assert.Single(Elements(checklist).OfType<CheckBox>(),
                item => AutomationProperties.GetName(item) == path);
        }
        finally { host.Close(); }

        async Task Layout()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            view.UpdateLayout();
        }
    });

    [Fact]
    public Task SeparateSingleRootNpmAnalysesPresentTheExactPathsForSameLeafNames() => OnSta(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT");
        Assert.True(parent is not null && Path.IsPathFullyQualified(parent)
            && !string.Equals(Path.GetPathRoot(parent), Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase));
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        using var firstNpm = new InspectionDiagnosticsTests.NpmFixture(first, edited: false);
        using var secondNpm = new InspectionDiagnosticsTests.NpmFixture(second, edited: false);
        var neighbor = Path.Combine(root, "keep.txt");
        File.WriteAllText(neighbor, "Unselected neighbor.\r\n");
        var (scanner, preferences) = CreateInspection(root, temp);
        var before = SealFiles(root);

        var firstPath = await Inspect(first, firstNpm.Modules);
        var secondPath = await Inspect(second, secondNpm.Modules);
        Assert.Equal(Path.GetFileName(firstPath), Path.GetFileName(secondPath));
        Assert.NotEqual(firstPath, secondPath);
        Assert.Equal(before, SealFiles(root));

        async Task<string> Inspect(string project, string expected)
        {
            List<string> presented = [];
            var handoffs = 0;
            using var view = new InspectionView(scanner, null, null, null,
                projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
                    (_, _, _, _, _) => { handoffs++; throw new InvalidOperationException("No deletion handoff is allowed."); }),
                testProjectFolderPresenter: item => { presented.Add(item.FullPath); return false; });
            var host = new Window { Content = view, Width = 858, Height = 623, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                host.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var model = Assert.IsType<InspectionViewModel>(view.DataContext);
                model.BindPreferences(preferences);
                Assert.True(model.AddRoots([project]));
                await model.PrepareScopeCommand.ExecuteAsync(null);
                Assert.Equal(new[] { project }, model.EffectiveScope);
                Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
                await model.AnalyzeCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();

                var checklist = FindControl<ItemsControl>(view, "InspectionProjectFolderChecklist");
                Assert.Equal(project, FindControl<TextBlock>(checklist, "InspectionProjectFolderParent").Text);
                var box = Assert.Single(Elements(checklist).OfType<CheckBox>());
                Assert.True(box.IsChecked);
                Assert.Equal(expected, AutomationProperties.GetName(box));
                var review = FindControl<Button>(view, "InspectionReviewMarkedProjectFolders");
                Assert.True(review.IsEnabled);
                Execute(review);
                var paths = FindControl<TextBox>(view, "InspectionMarkedProjectFolderPaths");
                Assert.True(paths.IsReadOnly);
                Assert.Equal(expected, paths.Text);
                Assert.False(model.SimulateCommand.CanExecute(null));
                Assert.False(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
                await model.ReviewProjectFolderPermanentCommand.ExecuteAsync(null);
                Assert.Null(model.ProjectFolderActionReport);
                Assert.Empty(model.ActionRows);
                Assert.Empty(presented);
                Assert.Equal(0, handoffs);
                Assert.Equal(before, SealFiles(root));
                return paths.Text;
            }
            finally { host.Close(); }
        }
    });

    private static (WindowsScanner Scanner, InspectionPreferences Preferences) CreateInspection(string root, string temp)
    {
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        return (new(new ScanProtectionContext(temp, [], settings)), preferences);
    }

    internal static string[] SealFiles(string project, params string[] neighbors) =>
        Directory.GetFiles(project, "*", SearchOption.AllDirectories).Concat(neighbors)
            .Order(StringComparer.Ordinal)
            .Select(path => $"{path}={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}").ToArray();

    internal static T FindControl<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Elements(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static void Execute(Button button) => Assert.IsAssignableFrom<ICommand>(button.Command).Execute(null);

    internal static void Toggle(CheckBox box)
    {
        var peer = Assert.IsType<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(box));
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle)).Toggle();
    }

    internal static IEnumerable<DependencyObject> Elements(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index))
            .SelectMany(child => Elements(child).Prepend(child));

    internal static async Task OnSta(Func<Task> check)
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

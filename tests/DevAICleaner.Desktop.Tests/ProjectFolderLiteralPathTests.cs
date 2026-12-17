using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;
using static DevAICleaner.Desktop.Tests.InspectionProjectFolderChecklistTests;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class ProjectFolderLiteralPathTests
{
    private const string NpmNotice = "npm · Solo inspección. No se puede mover a la Papelera ni eliminar permanentemente.";
    private static readonly Rect Viewport = new(0, 0, 858, 623);

    [Theory]
    [InlineData("proy_é", "bin")]
    [InlineData("proy_é", "obj")]
    [InlineData("proy_é", "node_modules")]
    [InlineData("proy_é__東京", "bin")]
    [InlineData("proy_é__東京", "obj")]
    [InlineData("proy_é__東京", "node_modules")]
    public Task FolderCheckboxShowsAndAnnouncesTheSameLiteralPath(string projectName, string leaf) =>
        WithChecklist(projectName, async (view, project, npmPaths, _) =>
        {
            var path = leaf == "node_modules" ? npmPaths[0] : Path.Combine(project, leaf);
            var checklist = FindControl<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var box = Box(checklist, path);
            var text = Assert.IsType<TextBlock>(box.Content);
            Assert.Contains(text, Elements(box));
            Assert.True(text.IsVisible);
            Assert.Equal(path, text.Text);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            var peer = Peer(box);
            Assert.Equal(leaf == "node_modules" ? NpmNotice : "", peer.GetHelpText());
            Assert.Equal(ToggleState.On, ToggleProvider(peer).ToggleState);
            Assert.Equal(path, peer.GetName());

            // Ask for room around the checkbox so DPI rounding at the clip edge doesn't determine the result.
            box.BringIntoView(new Rect(0, -2, box.ActualWidth, box.ActualHeight + 4));
            await Layout(view);
            var pane = FindControl<ScrollViewer>(view, "InspectionControls");
            var clip = Assert.IsType<ScrollContentPresenter>(pane.Template.FindName("PART_ScrollContentPresenter", pane));
            Assert.True(box.RenderSize.Width > 0 && box.RenderSize.Height > 0);
            var bounds = box.TransformToAncestor(clip).TransformBounds(new Rect(box.RenderSize));
            Assert.True(new Rect(clip.RenderSize).Contains(bounds), $"Checkbox {bounds} outside viewport {clip.RenderSize}.");
        });

    [Fact]
    public Task TogglingFoldersChangesOnlyTheExactRowAndPreview() =>
        WithChecklist("proy_é__東京", (view, project, npmPaths, _) =>
        {
            var checklist = FindControl<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var bin = Path.Combine(project, "bin");
            var obj = Path.Combine(project, "obj");
            var boxes = Elements(checklist).OfType<CheckBox>().ToArray();
            var orderedPaths = new[] { bin, obj }.Concat(npmPaths).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(orderedPaths, boxes.Select(box => Assert.IsType<TextBlock>(box.Content).Text));
            Assert.StartsWith(Path.GetDirectoryName(npmPaths[0])!, npmPaths[1], StringComparison.Ordinal);

            var review = FindControl<Button>(view, "InspectionReviewMarkedProjectFolders");
            var paths = FindControl<TextBox>(view, "InspectionMarkedProjectFolderPaths");
            Assert.True(paths.IsReadOnly);
            Review(orderedPaths);
            foreach (var target in boxes)
            {
                var exact = Assert.IsType<TextBlock>(target.Content).Text;
                var peer = Peer(target);
                Assert.Equal(exact, peer.GetName());
                var toggle = ToggleProvider(peer);
                toggle.Toggle();
                Assert.Equal(ToggleState.Off, toggle.ToggleState);
                Assert.Empty(paths.Text);
                Assert.Equal(boxes.Where(box => !ReferenceEquals(box, target)),
                    boxes.Where(box => box.IsChecked == true));
                Review(orderedPaths.Where(path => path != exact));
                toggle.Toggle();
                Assert.Equal(ToggleState.On, toggle.ToggleState);
                Assert.Empty(paths.Text);
                Review(orderedPaths);
            }

            void Review(IEnumerable<string> expected)
            {
                Assert.True(review.IsEnabled);
                review.Command.Execute(null);
                Assert.Equal(expected, paths.Text.ReplaceLineEndings("\n").Split('\n'));
            }

            return Task.CompletedTask;
        });

    [Fact]
    public Task NpmNoticeAndRefusalSurviveMarkingInMixedAndNpmOnlyPreviews() =>
        WithChecklist("proy_é", async (view, project, npmPaths, model) =>
        {
            var checklist = FindControl<ItemsControl>(view, "InspectionProjectFolderChecklist");
            var bin = Box(checklist, Path.Combine(project, "bin"));
            var obj = Box(checklist, Path.Combine(project, "obj"));
            var npm = Box(checklist, npmPaths[0]);
            var neighbor = Box(checklist, npmPaths[1]);
            Assert.Equal(NpmNotice, Peer(npm).GetHelpText());
            Assert.Equal(new[] { NpmNotice, NpmNotice }, Elements(checklist).OfType<TextBlock>()
                .Where(text => AutomationProperties.GetAutomationId(text) == "InspectionNpmFolderNotice" && text.IsVisible)
                .Select(text => text.Text));
            var review = FindControl<Button>(view, "InspectionReviewMarkedProjectFolders");
            var paths = FindControl<TextBox>(view, "InspectionMarkedProjectFolderPaths");
            var guidance = FindControl<TextBlock>(view, "InspectionMarkedProjectFolderAvailability");
            var recycle = FindControl<Button>(view, "InspectionReviewProjectFolderRecycle");
            var permanent = FindControl<Button>(view, "InspectionReviewProjectFolderPermanent");
            var simulate = FindControl<Button>(view, "InspectionSimulateMarkedProjectFolders");
            ToggleProvider(Peer(neighbor)).Toggle();
            await Refuse([Path.Combine(project, "bin"), Path.Combine(project, "obj"), npmPaths[0]]);
            ToggleProvider(Peer(bin)).Toggle();
            ToggleProvider(Peer(obj)).Toggle();
            await Refuse([npmPaths[0]]);

            // Removing the inspection-only mark is necessary before the eligible set can be offered.
            ToggleProvider(Peer(npm)).Toggle();
            ToggleProvider(Peer(bin)).Toggle();
            ToggleProvider(Peer(obj)).Toggle();
            review.Command.Execute(null);
            Assert.Equal(new[] { Path.Combine(project, "bin"), Path.Combine(project, "obj") },
                paths.Text.ReplaceLineEndings("\n").Split('\n'));
            Assert.True(recycle.IsEnabled);
            Assert.True(permanent.IsEnabled);
            Assert.True(simulate.IsEnabled);

            async Task Refuse(string[] expected)
            {
                Assert.True(review.IsEnabled);
                review.Command.Execute(null);
                Assert.Equal(expected, paths.Text.ReplaceLineEndings("\n").Split('\n'));
                Assert.Contains("solo inspección", guidance.Text);
                Assert.Contains(npmPaths[0], guidance.Text);
                Assert.DoesNotContain(npmPaths[1], guidance.Text);
                foreach (var button in new[] { recycle, permanent, simulate })
                {
                    Assert.False(button.IsEnabled);
                    var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);
                    Assert.False(command.CanExecute(null));
                    await command.ExecuteAsync(null);
                }
                Assert.Null(model.ProjectFolderActionReport);
                Assert.Null(model.ProjectFolderSimulationResults);
                Assert.Empty(model.ActionRows);
            }
        });

    [Fact]
    public Task ManualFileTemplateKeepsItsLiteralNameMarkAndAutomationId() => OnSta(async () =>
    {
        var path = Path.Combine(FixtureParent(), "proy_é__東京", "nota__α.txt");
        var row = new ManualRow(path);
        using var view = new InspectionView(new WindowsScanner())
        {
            DataContext = new { ManualFiles = new { Available = true, RowsForBinding = new[] { row } }, CanEditManualFiles = true }
        };
        using var source = Unshown(view);
        await Layout(view);
        var box = FindControl<CheckBox>(view, "InspectionManualFileMark");
        var text = Assert.Single(Elements(box).OfType<TextBlock>());
        Assert.Equal(path, text.Text);
        var peer = Peer(box);
        Assert.Equal("InspectionManualFileMark", peer.GetAutomationId());
        Assert.Equal($"Incluir en la simulación manual: {path}", peer.GetName());
        var toggle = ToggleProvider(peer);
        Assert.Equal(ToggleState.Off, toggle.ToggleState);
        toggle.Toggle();
        Assert.True(row.IsMarked);
        Assert.Equal(ToggleState.On, toggle.ToggleState);
    });

    private sealed class ManualRow(string path)
    {
        public string FullPath { get; } = path;
        public bool IsMarked { get; set; }
    }

    private static Task WithChecklist(string name,
        Func<InspectionView, string, string[], InspectionViewModel, Task> check) => OnSta(async () =>
    {
        var root = Path.Combine(FixtureParent(), $"literal-{Guid.NewGuid():N}");
        var project = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        using var npm = new InspectionDiagnosticsTests.NpmFixture(Path.Combine(project, "web_é"), edited: false);
        using var neighbor = new InspectionDiagnosticsTests.NpmFixture(Path.Combine(project, "web_é__東京"), edited: false);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings));
        var bin = Finding(DotnetCleanupFolderKind.Bin, "bin");
        var obj = Finding(DotnetCleanupFolderKind.RestoreObj, "obj");
        var before = SealFiles(project);
        List<string> requests = [];
        using var view = new InspectionView(scanner, null, null, null,
            projectFolders: new((_, _) => Task.FromResult(ImmutableArray.Create(bin, obj)),
                new InspectionProjectFolderCleanup(scanner, (_, _, _) => throw Unexpected("Recycle transport")),
                (_, _, _, _, _) => throw Unexpected("permanent disposition")),
            testProjectFolderPresenter: _ => throw Unexpected("confirmation"));
        using var source = Unshown(view);
        await Layout(view);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.BindPreferences(preferences);
        model.SetProjectFolderViewAttached(true);
        model.SetNpmProjectViewAttached(true);
        Assert.True(model.AddRoots([project]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
        await model.AnalyzeCommand.ExecuteAsync(null);
        await Layout(view);
        Assert.StartsWith("Análisis completo.", model.StatusText);
        await check(view, project, [npm.Modules, neighbor.Modules], model);
        Assert.Empty(requests);
        Assert.Equal(before, SealFiles(project));

        DotnetCleanupFolderEvidence Finding(DotnetCleanupFolderKind kind, string leaf)
        {
            var target = Directory.CreateDirectory(Path.Combine(project, leaf)).FullName;
            File.WriteAllText(Path.Combine(target, "synthetic.txt"), leaf);
            // The fake finding port supplies qualified rows; this test does not qualify a real .NET layout.
            return new(kind, target, project, project, default, default, "", "", [new("", true, default, default, null)]);
        }

        InvalidOperationException Unexpected(string request)
        {
            requests.Add(request);
            return new InvalidOperationException($"Unexpected {request}.");
        }
    });

    private static string FixtureParent()
    {
        var parent = Assert.IsType<string>(Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT"));
        Assert.True(Path.IsPathFullyQualified(parent));
        Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(parent), StringComparer.OrdinalIgnoreCase);
        return parent;
    }

    private static HwndSource Unshown(InspectionView view) =>
        new(new HwndSourceParameters("Literal path checkbox test")
        {
            WindowStyle = 0, Width = (int)Viewport.Width, Height = (int)Viewport.Height
        })
        { RootVisual = view };

    private static async Task Layout(InspectionView view)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        view.Measure(Viewport.Size);
        view.Arrange(Viewport);
        view.UpdateLayout();
    }

    private static CheckBox Box(ItemsControl checklist, string path) =>
        Assert.Single(Elements(checklist).OfType<CheckBox>(), box => (box.Content as TextBlock)?.Text == path);

    private static AutomationPeer Peer(CheckBox box)
    {
        var peer = Assert.IsAssignableFrom<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(box));
        Assert.Equal(AutomationControlType.CheckBox, peer.GetAutomationControlType());
        Assert.True(peer.IsEnabled());
        Assert.True(peer.IsKeyboardFocusable());
        Assert.True(box.IsTabStop);
        Assert.False(box.IsKeyboardFocused);
        return peer;
    }

    private static IToggleProvider ToggleProvider(AutomationPeer peer) =>
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
}

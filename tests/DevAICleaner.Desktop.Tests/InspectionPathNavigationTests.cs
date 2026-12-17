using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionPathNavigationTests
{
    // At the 880 × 690 shell minimum, MR18 measured 818.8 DIPs inside the
    // inspection view's 24-DIP horizontal margin. Use a smaller content host.
    private static readonly Rect Viewport = new(0, 0, 842, 600);
    private const string FirstSuffix = "_A17.tmp";
    private const string SecondSuffix = "_B29.tmp";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ScanPathNavigationTracksTheActiveTab(bool markedTab) => InspectionPathReviewTests.OnSta(async () =>
    {
        var (temp, scope, settings) = CreateFixture();
        var paths = CreatePaths(scope, depth: 5);
        foreach (var file in paths)
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));

        using var view = new InspectionView(new WindowsScanner(new ScanProtectionContext(temp, [], settings)));
        using var host = InspectionPathReviewTests.HostUnshown(view, Viewport);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([scope]));
        await Analyze(model);
        Assert.Equal(paths, model.VisibleRows.Select(row => row.FullPath).Order());
        model.SelectVisibleCommand.Execute(null);
        Assert.True(model.SimulateCommand.CanExecute(null));
        await model.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(model.Preview);
        var tabs = Named<TabControl>(view, "DetailsTabs");
        var marked = Named<TabItem>(view, "MarkedSelectionTab");
        var simulated = Named<TabItem>(view, "SimulationDetailTab");
        var tab = markedTab ? marked : simulated;
        var otherTab = markedTab ? simulated : marked;
        tabs.SelectedItem = tab;
        await Layout(view);
        var grid = Assert.IsType<DataGrid>(tab.Content);
        Assert.Equal(2, grid.Items.Count);
        Assert.Equal(-1, grid.SelectedIndex);
        var path = new PathControls(view, "SelectedRowPath");
        path.AssertEmpty();

        var first = grid.Items.Cast<object>().Single(row => FullPath(row) == paths[0]);
        var second = grid.Items.Cast<object>().Single(row => FullPath(row) == paths[1]);
        grid.SelectedItem = first;
        await Layout(view);
        await path.AssertRoundTrip(paths[0], FirstSuffix);
        Assert.Same(first, grid.SelectedItem);
        await path.Invoke(path.End);
        grid.SelectedItem = second;
        await Layout(view);
        path.AssertAtStart(paths[1], SecondSuffix);
        await path.Invoke(path.End);
        Assert.True(path.SuffixVisible(SecondSuffix));

        // A tab switch also resets the viewport when the other grid
        // selects the very same literal path.
        var otherGrid = Assert.IsType<DataGrid>(otherTab.Content);
        otherGrid.SelectedItem = otherGrid.Items.Cast<object>().Single(row => FullPath(row) == paths[1]);
        tabs.SelectedItem = otherTab;
        await Layout(view);
        path.AssertAtStart(paths[1], SecondSuffix);
        otherGrid.SelectedItem = otherGrid.Items.Cast<object>().Single(row => FullPath(row) == paths[0]);
        await Layout(view);
        path.AssertAtStart(paths[0], FirstSuffix);
        await path.Invoke(path.End);
        Assert.True(path.SuffixVisible(FirstSuffix));
        tabs.SelectedItem = tab;
        await Layout(view);
        path.AssertAtStart(paths[1], SecondSuffix);
        await path.Invoke(path.End);
        grid.SelectedIndex = -1;
        await Layout(view);
        path.AssertEmpty();
        Assert.Equal(2, model.SelectionCount);
        Assert.All(model.ActionRows, row => Assert.True(row.IsMarked));
        Assert.Same(preview, model.Preview);
        Assert.False(view.IsKeyboardFocusWithin);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManualPathNavigationTracksOnlyItsOwnSelection(bool simulation) =>
        InspectionPathReviewTests.OnSta(async () =>
    {
        var (temp, scope, settings) = CreateFixture(manual: true);
        var paths = CreatePaths(scope, depth: 3);
        var folder = Path.GetDirectoryName(paths[0])!;
        var settingsDirectory = Path.GetDirectoryName(settings)!;
        var protection = new ScanProtectionContext(temp, [settingsDirectory], settings);
        var scanner = new WindowsScanner(protection);
        ApprovedRootRegistry Registry() => new(settingsDirectory, protection);
        var registry = Registry();
        var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
        Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(snapshot, folder, ScanSettings.Default).Status);
        var choices = new Queue<string>(paths);
        using var model = new InspectionViewModel(new InspectionScanner(scanner), new ForbiddenPathActions(),
            manualScanner: scanner, pickManualFile: _ => choices.Dequeue());
        using var view = new InspectionView(scanner) { DataContext = model };
        using var host = InspectionPathReviewTests.HostUnshown(view, Viewport);
        // The unshown HwndSource has no WPF Window for the native file chooser.
        // Bind the live model with a synthetic chooser and no cleanup ports.
        model.SetManualFileViewAttached(true);
        using var saved = new ApprovedRootsViewModel(Registry, model, () => null, () => true, () => { });
        await saved.RefreshCommand.ExecuteAsync(null);
        saved.SelectedRow = Assert.Single(saved.Rows);
        Assert.True(saved.UseCommand.CanExecute(null));
        await saved.UseCommand.ExecuteAsync(null);
        await Analyze(model);
        foreach (var expected in paths)
        {
            Assert.True(model.PickManualFileCommand.CanExecute(null));
            await model.PickManualFileCommand.ExecuteAsync(null);
            Assert.Equal(expected, model.ManualFiles.Rows[^1].FullPath);
        }
        foreach (var row in model.ManualFiles.Rows)
            row.IsMarked = true;
        Assert.True(model.SimulateManualFilesCommand.CanExecute(null));
        await model.SimulateManualFilesCommand.ExecuteAsync(null);
        var preview = model.ManualFiles.Preview;
        Assert.NotNull(preview);
        Assert.Equal(paths, preview.Entries.Select(row => row.FullPath));

        var list = Named<ListBox>(view, "ManualFilesList");
        var results = Named<DataGrid>(view, "ManualSimulationResults");
        var selector = simulation ? (Selector)results : list;
        var otherSelector = simulation ? (Selector)list : results;
        var otherPath = Named<TextBox>(view, simulation ? "ManualFilePath" : "ManualSimulationPath");
        await Layout(view);
        var path = new PathControls(view, simulation ? "ManualSimulationPath" : "ManualFilePath");
        path.AssertEmpty();
        otherSelector.SelectedIndex = 0;
        Assert.Equal(paths[0], otherPath.Text);
        selector.SelectedIndex = 0;
        path.Box.BringIntoView();
        await Layout(view);
        await path.AssertRoundTrip(paths[0], FirstSuffix);
        Assert.Equal(0, selector.SelectedIndex);
        await path.Invoke(path.End);
        selector.SelectedIndex = 1;
        await Layout(view);
        path.AssertAtStart(paths[1], SecondSuffix);
        await path.Invoke(path.End);
        Assert.True(path.SuffixVisible(SecondSuffix));
        Assert.Equal(0, otherSelector.SelectedIndex);
        Assert.Equal(paths[0], otherPath.Text);
        selector.SelectedIndex = -1;
        await Layout(view);
        path.AssertEmpty();
        Assert.All(model.ManualFiles.Rows, row => Assert.True(row.IsMarked));
        Assert.Same(preview, model.ManualFiles.Preview);
        Assert.Empty(model.ActionRows);
        Assert.Null(model.Preview);

        selector.SelectedIndex = 0;
        await Layout(view);
        path.AssertAtStart(paths[0], FirstSuffix);
        await path.Invoke(path.End);
        Assert.True(model.ClearManualFilesCommand.CanExecute(null));
        model.ClearManualFilesCommand.Execute(null);
        await Layout(view);
        path.AssertEmpty();
        Assert.Empty(otherPath.Text);
        Assert.False(view.IsKeyboardFocusWithin);
    });

    private static (string Temp, string Scope, string Settings) CreateFixture(bool manual = false)
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
        var root = Path.Combine(parent, $"nav-{Guid.NewGuid():N}");
        var temp = Path.Combine(root, "temp");
        var settings = Path.Combine(root, "settings", "settings.json");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        return (temp, Path.Combine(manual ? root : temp, "selected"), settings);
    }

    private static string[] CreatePaths(string folder, int depth)
    {
        for (var i = 0; i < depth; i++)
            folder = Path.Combine(folder, new string('W', 148));
        Directory.CreateDirectory(folder);
        var paths = new[] { FirstSuffix, SecondSuffix }
            .Select(suffix => Path.Combine(folder, "detalle" + suffix)).ToArray();
        foreach (var path in paths)
            File.WriteAllText(path, "Synthetic path navigation fixture.");
        return paths;
    }

    private static async Task Analyze(InspectionViewModel model)
    {
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
    }

    private static string FullPath(object row) => row switch
    {
        InspectionRow data => data.FullPath,
        SimulationEntry entry => entry.FullPath,
        _ => throw new InvalidOperationException("Expected a scan detail row.")
    };

    private static T Named<T>(InspectionView view, string name) =>
        Assert.IsType<T>(view.FindName(name));

    private static async Task Layout(InspectionView view)
    {
        view.Measure(Viewport.Size);
        view.Arrange(Viewport);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        view.UpdateLayout();
    }

    private static IEnumerable<DependencyObject> VisualParents(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }

    private sealed class PathControls(InspectionView view, string name)
    {
        internal TextBox Box { get; } = Named<TextBox>(view, name);
        internal Button Start { get; } = Named<Button>(view, name + "Start");
        internal Button End { get; } = Named<Button>(view, name + "End");

        internal void AssertEmpty()
        {
            Assert.Empty(Box.Text);
            Assert.Empty(Box.SelectedText);
            Assert.Equal(0, Box.HorizontalOffset);
            Assert.Equal(0, Box.VerticalOffset);
            Assert.False(Start.IsEnabled && Start.IsVisible);
            Assert.False(End.IsEnabled && End.IsVisible);
        }

        internal void AssertAtStart(string expected, string suffix)
        {
            Assert.Equal(expected, Box.Text);
            Assert.Equal(0, Box.HorizontalOffset);
            Assert.Equal(0, Box.VerticalOffset);
            Assert.True(TextVisible(0, 3));
            Assert.False(SuffixVisible(suffix));
        }

        internal async Task AssertRoundTrip(string expected, string suffix)
        {
            Assert.True(Box.IsReadOnly && Box.Focusable && Box.IsTabStop);
            var accessibleNames = new List<string>();
            foreach (var button in new[] { Start, End })
            {
                Assert.True(button.IsVisible && button.IsEnabled && button.Focusable && button.IsTabStop);
                Assert.NotNull(button.FocusVisualStyle);
                var name = Peer(button).GetName();
                Assert.Contains(Assert.IsType<string>(button.Content), name, StringComparison.OrdinalIgnoreCase);
                accessibleNames.Add(name);
                Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(button.ToolTip)));
                AssertReachable(button);
            }
            Assert.NotEqual(accessibleNames[0], accessibleNames[1]);
            AssertReachable(Box);
            AssertAtStart(expected, suffix);
            Assert.True(ApplicationCommands.SelectAll.CanExecute(null, Box));
            ApplicationCommands.SelectAll.Execute(null, Box);
            Assert.Equal(expected, Box.SelectedText);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, Box));
            var focus = Keyboard.FocusedElement;
            await Invoke(End);
            Assert.True(SuffixVisible(suffix));
            Assert.False(TextVisible(0, 3));
            Assert.Equal(expected, Box.Text);
            Assert.Equal(expected, Box.SelectedText);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, Box));
            Assert.Same(focus, Keyboard.FocusedElement);
            await Invoke(Start);
            AssertAtStart(expected, suffix);
            Assert.Equal(expected, Box.SelectedText);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, Box));
            Assert.Same(focus, Keyboard.FocusedElement);
        }

        internal async Task Invoke(Button button)
        {
            Assert.IsAssignableFrom<IInvokeProvider>(Peer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await Layout(view);
        }

        private static ButtonAutomationPeer Peer(Button button) =>
            Assert.IsType<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(button));

        private void AssertReachable(FrameworkElement element)
        {
            var local = new Rect(element.RenderSize);
            Assert.True(local.Width > 0 && local.Height > 0);
            Assert.True(Viewport.Contains(element.TransformToAncestor(view).TransformBounds(local)));
            foreach (var clip in VisualParents(element).OfType<ScrollContentPresenter>())
                Assert.True(new Rect(clip.RenderSize).Contains(element.TransformToAncestor(clip).TransformBounds(local)));
        }

        internal bool SuffixVisible(string suffix)
        {
            Assert.EndsWith(suffix, Box.Text, StringComparison.Ordinal);
            return TextVisible(Box.Text.Length - suffix.Length, suffix.Length);
        }

        private bool TextVisible(int start, int count)
        {
            var scroll = Assert.IsType<ScrollViewer>(Box.Template.FindName("PART_ContentHost", Box));
            var presenter = Assert.IsType<ScrollContentPresenter>(scroll.Template.FindName("PART_ScrollContentPresenter", scroll));
            var transform = Box.TransformToDescendant(presenter);
            var bounds = new Rect(presenter.RenderSize);
            // Account for cancellation when WPF subtracts the scroll translation.
            var scale = Math.Max(scroll.ExtentWidth, scroll.ExtentHeight);
            var rounding = 4 * (Math.BitIncrement(scale) - scale);
            bounds.Inflate(rounding, rounding);
            return Enumerable.Range(start, count).All(index => new[] { false, true }.All(trailing =>
            {
                var edge = Box.GetRectFromCharacterIndex(index, trailing);
                return !edge.IsEmpty && bounds.Contains(transform.TransformBounds(edge));
            }));
        }
    }

    private sealed class ForbiddenPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException("No clipboard writes in this test.");
        public void OpenFolder(string folder) => throw new InvalidOperationException("No Shell in this test.");
    }
}

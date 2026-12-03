using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionViewTests
{
    [Fact]
    public Task UnshownViewHasStableControlsAndNoStartupScanOrSimulation() => WithUnshownView((view, scanner) =>
    {
        Assert.Equal("InspectionWorkspace", AutomationProperties.GetAutomationId(view));
        Assert.Empty(Find<ListBox>(view, "InspectionRoots").Items);
        Assert.Empty(Find<DataGrid>(view, "InspectionPreview").Items);
        Assert.False(Find<Button>(view, "InspectionAnalyze").IsEnabled);
        Assert.False(Find<Button>(view, "InspectionSimulate").IsEnabled);
        Assert.False(Find<Button>(view, "InspectionSelectVisible").IsEnabled);
        Assert.True(Find<Button>(view, "InspectionAddRoots").Focusable);
        Assert.NotNull(Find<Button>(view, "InspectionAddRoots").FocusVisualStyle);
        Assert.Equal("IA y desarrollo", Find<ComboBox>(view, "InspectionMode").Text);
        Assert.Equal("Todas", Find<ComboBox>(view, "InspectionCategory").Text);
        Assert.Equal("Todos", Find<ComboBox>(view, "InspectionRisk").Text);
        Assert.Equal("Cualquiera", Find<ComboBox>(view, "InspectionAge").Text);
        var grid = Find<DataGrid>(view, "InspectionResults");
        Assert.True(grid.IsReadOnly);
        Assert.True(grid.EnableRowVirtualization);
        Assert.True(grid.EnableColumnVirtualization);
        Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(grid));
        Assert.Equal(DataGridClipboardCopyMode.None, grid.ClipboardCopyMode);
        Assert.Empty(grid.Items);
        Assert.Equal(0, scanner.Calls);
    });

    [Fact]
    public Task SimulationRemainsSeparateFromBothDisabledCommandlessActions() => WithUnshownView((view, _) =>
    {
        var simulate = Find<Button>(view, "InspectionSimulate");
        Assert.Equal("_Simular", simulate.Content);
        Assert.NotNull(simulate.Command);

        var recycle = Find<Button>(view, "InspectionRecycleUnavailable");
        Assert.Equal("Mover a Papelera", recycle.Content);
        Assert.False(recycle.IsEnabled);
        Assert.Null(recycle.Command);

        var delete = Find<Button>(view, "InspectionPermanentDeleteUnavailable");
        Assert.Equal("Eliminar permanentemente", delete.Content);
        Assert.False(delete.IsEnabled);
        Assert.Null(delete.Command);
    });

    [Theory]
    [InlineData("InspectionSimulate", "InspectionSimulateDescription",
        "Simular muestra una vista previa, no una confirmación. No cambia archivos.")]
    [InlineData("InspectionRecycleUnavailable", "InspectionRecycleDescription",
        "Papelera no disponible: falta garantizar que se mueva el archivo exacto verificado y que el original quede intacto si no se puede reciclar.")]
    [InlineData("InspectionPermanentDeleteUnavailable", "InspectionPermanentDeleteDescription",
        "Borrado permanente no disponible: falta verificar que el archivo siga en la ubicación autorizada antes de eliminarlo.")]
    public Task ActionHasItsOwnVisibleWrappingAutomationDescription(
        string actionId, string descriptionId, string expected) => WithUnshownView((view, _) =>
    {
        var action = Find<Button>(view, actionId);
        var description = Find<TextBlock>(view, descriptionId);
        var group = Assert.IsAssignableFrom<Panel>(action.Parent);
        Assert.Same(group, description.Parent);
        Assert.Same(description, group.Children[group.Children.IndexOf(action) + 1]);
        // WPF's UI Automation control view requires a presentation source. Omit
        // WS_VISIBLE so the test never shows or activates a desktop window.
        using var source = new HwndSource(new HwndSourceParameters("Inspection test") { WindowStyle = 0 });
        source.RootVisual = view;
        var viewport = new Rect(0, 0, 840, 620);
        view.Measure(viewport.Size);
        view.Arrange(viewport);
        Assert.True(description.IsVisible);
        Assert.True(description.ActualWidth > 0 && description.ActualHeight > 0);
        Assert.True(viewport.Contains(description.TransformToAncestor(view).TransformBounds(new Rect(description.RenderSize))));
        Assert.True(description.IsEnabled);
        Assert.Equal(TextWrapping.Wrap, description.TextWrapping);
        Assert.Equal(expected, description.Text);

        var peer = Assert.IsType<TextBlockAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(description));
        Assert.True(peer.IsControlElement());
        Assert.Equal(descriptionId, peer.GetAutomationId());
        Assert.Equal(expected, peer.GetName());
    });

    [Theory]
    [InlineData(858, 623)] // Viewport inside the 880 × 690 minimum window.
    [InlineData(1158, 723)] // Viewport inside the 1180 × 790 default window.
    public Task PopulatedInspectionKeepsActionsVisibleAndControlsReachable(int width, int height) => OnSta(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
        var fixture = Path.Combine(parent, $"inspection-layout-{Guid.NewGuid():N}");
        var temp = Path.Combine(fixture, "temp");
        var scope = Path.Combine(temp, "selected");
        var settings = Path.Combine(fixture, "settings.json");
        var file = Path.Combine(scope, "stale.tmp");
        var viewport = new Rect(0, 0, width, height);
        try
        {
            Directory.CreateDirectory(scope);
            File.WriteAllText(file, "Synthetic inspection layout fixture.");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
            File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            using var view = new InspectionView(new WindowsScanner(new ScanProtectionContext(temp, [], settings)));
            using var source = new HwndSource(new HwndSourceParameters("Inspection layout test")
            {
                WindowStyle = 0, Width = width, Height = height
            });
            source.RootVisual = view;
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([scope]));
            Assert.True(model.PrepareScopeCommand.CanExecute(null));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.NotEmpty(Find<ListBox>(view, "InspectionEffectiveScope").Items);
            Assert.True(model.AnalyzeCommand.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(file, Assert.Single(model.VisibleRows).FullPath);
            model.SelectVisibleCommand.Execute(null);
            Assert.True(model.SimulateCommand.CanExecute(null));
            await model.SimulateCommand.ExecuteAsync(null);
            Assert.Single(Assert.IsType<SimulationPreview>(model.Preview).Entries);
            Assert.Contains("1 verificados", Find<TextBlock>(view, "InspectionPreviewSummary").Text);

            view.Measure(viewport.Size);
            view.Arrange(viewport);
            AssertActionArea();

            var pane = Find<ScrollViewer>(view, "InspectionControls");
            Assert.Equal("Controles de análisis y selección", AutomationProperties.GetName(pane));
            Assert.True(pane.Focusable && pane.IsTabStop);
            Assert.True(pane.ScrollableHeight > 0);
            var panePeer = Assert.IsType<ScrollViewerAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(pane));
            Assert.True(Assert.IsAssignableFrom<IScrollProvider>(panePeer.GetPattern(PatternInterface.Scroll)).VerticallyScrollable);
            var clip = Assert.IsType<ScrollContentPresenter>(pane.Template.FindName("PART_ScrollContentPresenter", pane));
            pane.ScrollToTop();
            view.UpdateLayout();
            Assert.Equal(0, pane.VerticalOffset);
            AssertFits(Find<ComboBox>(view, "InspectionMode"), clip, new Rect(clip.RenderSize));
            foreach (var id in new[] { "InspectionProtectFolder", "InspectionPreviewScope", "InspectionAnalyze",
                         "InspectionSearch", "InspectionSelectVisible" })
            {
                var control = Find<Control>(view, id);
                control.BringIntoView();
                view.UpdateLayout();
                AssertFits(control, clip, new Rect(clip.RenderSize));
            }
            pane.ScrollToEnd();
            view.UpdateLayout();
            Assert.Equal(pane.ScrollableHeight, pane.VerticalOffset);
            AssertFits(Find<TextBox>(view, "InspectionActivePath"), clip, new Rect(clip.RenderSize));
            AssertActionArea();

            var results = Find<DataGrid>(view, "InspectionResults");
            AssertGrid(results, 90);
            var preview = Find<DataGrid>(view, "InspectionPreview");
            var previewTab = Assert.IsType<TabItem>(preview.Parent);
            var tabs = Assert.IsType<TabControl>(ItemsControl.ItemsControlFromItemContainer(previewTab));
            var marked = Assert.IsType<DataGrid>(Assert.IsType<TabItem>(tabs.SelectedItem).Content);
            Assert.Single(marked.Items);
            AssertGrid(marked, 40);
            tabs.SelectedItem = previewTab;
            view.UpdateLayout();
            Assert.Single(preview.Items);
            AssertGrid(preview, 40);

            void AssertActionArea()
            {
                foreach (var id in new[] { "InspectionSimulate", "InspectionRecycleUnavailable",
                             "InspectionPermanentDeleteUnavailable", "InspectionSimulateDescription",
                             "InspectionRecycleDescription", "InspectionPermanentDeleteDescription", "InspectionPreviewSummary" })
                    AssertFits(Find<FrameworkElement>(view, id), view, viewport);
            }

            void AssertGrid(DataGrid grid, double minimumHeight)
            {
                AssertFits(grid, view, viewport);
                Assert.True(grid.ActualHeight >= minimumHeight);
                Assert.True(grid.EnableRowVirtualization);
                Assert.True(grid.EnableColumnVirtualization);
                Assert.True(ScrollViewer.GetCanContentScroll(grid));
                Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(grid));
            }
        }
        finally
        {
            File.Delete(file);
            File.Delete(settings);
            if (Directory.Exists(scope)) Directory.Delete(scope);
            if (Directory.Exists(temp)) Directory.Delete(temp);
            if (Directory.Exists(fixture)) Directory.Delete(fixture);
        }
    });

    private static void AssertFits(FrameworkElement element, Visual ancestor, Rect viewport)
    {
        var bounds = element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
        Assert.True(element.IsVisible && bounds.Width > 0 && bounds.Height > 0 && viewport.Contains(bounds),
            $"{AutomationProperties.GetAutomationId(element)} ({bounds}) must fit in {viewport}.");
    }

    private static Task WithUnshownView(Action<InspectionView, NeverRead> check) => OnSta(() =>
    {
        var scanner = new NeverRead();
        using var view = new InspectionView(scanner);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        check(view, scanner);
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        return Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

        static IEnumerable<DependencyObject> Descendants(DependencyObject current)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var nested in Descendants(child))
                    yield return nested;
            }
        }
    }

    private sealed class NeverRead : IReadOnlyScanner
    {
        internal int Calls { get; private set; }

        public Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken,
            IProgress<ScanProgress>? progress)
        {
            Calls++;
            throw new InvalidOperationException("The view must not read at startup.");
        }

        public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, CleanItem item,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("The view must not read at startup.");
        }
    }
}

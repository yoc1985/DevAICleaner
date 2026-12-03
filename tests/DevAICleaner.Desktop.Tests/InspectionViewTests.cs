using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;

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

    private static async Task WithUnshownView(Action<InspectionView, NeverRead> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var scanner = new NeverRead();
                using var view = new InspectionView(scanner);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                check(view, scanner);
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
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

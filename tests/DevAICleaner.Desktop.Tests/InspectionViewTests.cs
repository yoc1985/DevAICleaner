using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionViewTests
{
    [Fact]
    public async Task UnshownViewHasStableControlsAndNoStartupScanOrSimulation()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var scanner = new NeverRead();
                using var view = new InspectionView(scanner);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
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

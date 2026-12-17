using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionPathReviewTests
{
    [Theory]
    [InlineData("Selección marcada")]
    [InlineData("Detalle de simulación")]
    public Task ActiveRowExposesItsExactPathWithoutChangingMarks(string tabHeader) => OnSta(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
        var fixture = Path.Combine(parent, $"path-review-{Guid.NewGuid():N}");
        var temp = Path.Combine(fixture, "temp");
        var scope = Path.Combine(temp, "selected");
        var folder = scope;
        for (var i = 0; i < 5; i++)
            folder = Path.Combine(folder, new string('W', 160));
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "alpha.tmp");
        var second = Path.Combine(folder, "omega.tmp");
        foreach (var path in new[] { first, second })
        {
            File.WriteAllText(path, "Synthetic inspection path review fixture.");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        }
        var settings = Path.Combine(fixture, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");

        using var view = new InspectionView(new WindowsScanner(new ScanProtectionContext(temp, [], settings)));
        // The real view and automation peers are attached without showing a desktop window.
        var viewport = new Rect(0, 0, 858, 623);
        using var source = HostUnshown(view, viewport);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([scope]));
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(new[] { first, second }, model.VisibleRows.Select(row => row.FullPath).Order());
        model.SelectVisibleCommand.Execute(null);
        Assert.True(model.SimulateCommand.CanExecute(null));
        await model.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(model.Preview);
        Assert.Equal(2, preview.CurrentCount);

        var tabs = Assert.IsType<TabControl>(view.FindName("DetailsTabs"));
        var tab = Assert.Single(tabs.Items.OfType<TabItem>(), item => Equals(item.Header, tabHeader));
        tabs.SelectedItem = tab;
        var grid = Assert.IsType<DataGrid>(tab.Content);
        view.Measure(viewport.Size);
        view.Arrange(viewport);
        view.UpdateLayout();
        Assert.Equal(2, grid.Items.Count);
        Assert.Equal(-1, grid.SelectedIndex);

        var detail = Assert.Single(Descendants(view).OfType<TextBox>(),
            box => AutomationProperties.GetAutomationId(box) == "InspectionSelectedRowPath");
        Assert.True(detail.IsVisible && detail.Focusable && detail.IsTabStop && detail.IsEnabled);
        Assert.NotEmpty(AutomationProperties.GetName(detail));
        Assert.True(detail.IsReadOnly && detail.IsReadOnlyCaretVisible);
        Assert.NotNull(detail.FocusVisualStyle);
        Assert.Single(Descendants(view).OfType<Label>(), label => ReferenceEquals(label.Target, detail));
        Assert.Empty(detail.Text);
        var peer = Assert.IsType<TextBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(detail));
        var value = Assert.IsAssignableFrom<IValueProvider>(peer.GetPattern(PatternInterface.Value));
        Assert.True(value.IsReadOnly);

        grid.SelectedIndex = 0;
        view.UpdateLayout();
        AccessKeyManager.ProcessKey(source, "F", isMultiple: false);
        Assert.Same(detail, FocusManager.GetFocusedElement(FocusManager.GetFocusScope(detail)));
        var firstDetail = SelectedPath(grid);
        Assert.Contains(firstDetail, new[] { first, second });
        Assert.Equal(firstDetail, detail.Text);
        Assert.Equal(firstDetail, value.Value);
        Assert.True(ApplicationCommands.SelectAll.CanExecute(null, detail));
        ApplicationCommands.SelectAll.Execute(null, detail);
        Assert.Equal(firstDetail, detail.SelectedText);
        Assert.Equal(TextWrapping.Wrap, detail.TextWrapping);
        Assert.True(detail.LineCount > 1);
        detail.ScrollToHome();
        view.UpdateLayout();
        Assert.Equal(0, detail.VerticalOffset);
        detail.ScrollToEnd();
        view.UpdateLayout();
        Assert.True(detail.VerticalOffset > 0);
        Assert.Equal(detail.LineCount - 1, detail.GetLastVisibleLineIndex());
        Assert.True(viewport.Contains(detail.TransformToAncestor(view).TransformBounds(new Rect(detail.RenderSize))));
        Assert.True(grid.ActualHeight >= 40);
        Assert.True(grid.IsReadOnly && grid.EnableRowVirtualization && grid.EnableColumnVirtualization);
        Assert.True(ScrollViewer.GetCanContentScroll(grid));
        Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(grid));

        grid.SelectedIndex = 1;
        Assert.Equal(firstDetail == first ? second : first, SelectedPath(grid));
        Assert.Equal(SelectedPath(grid), detail.Text);
        grid.SelectedIndex = -1;
        Assert.Empty(detail.Text);
        Assert.Empty(detail.SelectedText);
        Assert.Equal(2, model.SelectionCount);
        Assert.All(model.ActionRows, row => Assert.True(row.IsMarked));
        Assert.Same(preview, model.Preview);

        var otherTab = Assert.Single(tabs.Items.OfType<TabItem>(),
            item => item != tab && item.Content is DataGrid);
        tabs.SelectedItem = otherTab;
        var otherGrid = Assert.IsType<DataGrid>(otherTab.Content);
        otherGrid.SelectedIndex = 1;
        Assert.Equal(SelectedPath(otherGrid), detail.Text);
        tabs.SelectedItem = tab;
        Assert.Empty(detail.Text);
        grid.SelectedIndex = 0;
        Assert.Equal(firstDetail, detail.Text);
        model.RemoveRoot(scope);
        Assert.Empty(grid.Items);
        Assert.Empty(otherGrid.Items);
        Assert.Empty(detail.Text);
        Assert.Equal(0, model.SelectionCount);
        Assert.Null(model.Preview);
    });

    private static string SelectedPath(DataGrid grid) => grid.SelectedItem switch
    {
        InspectionRow row => row.FullPath,
        SimulationEntry entry => entry.FullPath,
        _ => throw new InvalidOperationException("The selected item must be an inspection or simulation row.")
    };

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

    internal static HwndSource HostUnshown(InspectionView view, Rect viewport) =>
        new(new HwndSourceParameters("Inspection path view test")
        {
            WindowStyle = 0, Width = (int)viewport.Width, Height = (int)viewport.Height
        })
        { RootVisual = view };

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

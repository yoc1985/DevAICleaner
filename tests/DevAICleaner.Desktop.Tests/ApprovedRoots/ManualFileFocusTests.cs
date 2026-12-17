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
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

[Collection("Closeout WPF")]
public sealed class ManualFileFocusTests
{
    private static readonly Rect Viewport = new(0, 0, 880, 690);

    [Fact]
    public Task WithoutToggleTheLiveCheckboxKeepsLogicalFocus() =>
        InManualView(initiallyMarked: false, toggle: false, focusCheckbox: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MarkAndUnmarkKeepLogicalFocusOnTheLiveCheckbox(bool initiallyMarked) =>
        InManualView(initiallyMarked, toggle: true, focusCheckbox: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MarkAndUnmarkDoNotMoveUnrelatedLogicalFocus(bool initiallyMarked) =>
        InManualView(initiallyMarked, toggle: true, focusCheckbox: false);

    [Fact]
    public Task RemoveAndClearStillUpdateTheBoundListAndRejectStaleMarks() => WithManualView(async (view, model) =>
    {
        using var source = CreateUnshownSource(view);
        await DrainLayout(view);
        var list = Assert.IsType<ListBox>(view.FindName("ManualFilesList"));
        var first = model.ManualFiles.Rows[0];
        var second = model.ManualFiles.Rows[1];
        list.SelectedItem = second;
        var remove = Assert.Single(Descendants(view).OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "InspectionRemoveManualFile");
        Assert.Same(second, remove.CommandParameter);
        Assert.True(remove.Command.CanExecute(remove.CommandParameter));
        remove.Command.Execute(remove.CommandParameter);
        await DrainLayout(view);
        Assert.Same(first, Assert.Single(list.Items.Cast<ManualFileRow>()));
        second.IsMarked = true;
        Assert.False(second.IsMarked);

        Assert.True(model.ClearManualFilesCommand.CanExecute(null));
        model.ClearManualFilesCommand.Execute(null);
        await DrainLayout(view);
        Assert.Empty(list.Items);
        Assert.False(model.ClearManualFilesCommand.CanExecute(null));
        first.IsMarked = true;
        Assert.False(first.IsMarked);
    });

    private static Task InManualView(bool initiallyMarked, bool toggle, bool focusCheckbox) => WithManualView(async (view, model) =>
    {
        var first = model.ManualFiles.Rows[0];
        var second = model.ManualFiles.Rows[1];
        if (initiallyMarked)
        {
            first.IsMarked = true;
            Assert.True(model.SimulateManualFilesCommand.CanExecute(null));
            await model.SimulateManualFilesCommand.ExecuteAsync(null);
            Assert.Equal(first.FullPath, Assert.Single(Assert.IsType<ManualSimulationPreview>(model.ManualFiles.Preview).Entries).FullPath);
        }

        FocusManager.SetIsFocusScope(view, true);
        var list = Assert.IsType<ListBox>(view.FindName("ManualFilesList"));
        var path = Assert.IsType<TextBox>(view.FindName("ManualFilePath"));
        var simulate = Assert.IsType<Button>(view.FindName("SimulateManualFiles"));
        await DrainLayout(view);
        list.SelectedItem = second;
        var originalCheckbox = FindCheckbox(list, first);
        var originalFocus = focusCheckbox ? (Control)originalCheckbox : path;
        Assert.Same(view, FocusManager.GetFocusScope(originalFocus));
        // Seed logical focus before a presentation source exists, so WPF has no HWND focus provider.
        Assert.Null(PresentationSource.FromVisual(originalFocus));
        FocusManager.SetFocusedElement(view, originalFocus);

        using var source = CreateUnshownSource(view);
        await DrainLayout(view);
        Assert.Same(source, PresentationSource.FromVisual(originalFocus));
        Assert.Same(originalCheckbox, FindCheckbox(list, first));
        Assert.Same(originalFocus, FocusManager.GetFocusedElement(view));
        Assert.True(originalFocus.IsFocused);
        Assert.False(view.IsKeyboardFocusWithin);
        Assert.Equal(initiallyMarked, originalCheckbox.IsChecked);
        Assert.Equal(second.FullPath, path.Text);

        if (toggle)
            ((IToggleProvider)new CheckBoxAutomationPeer(originalCheckbox)).Toggle();
        await DrainLayout(view);

        var expectedMark = initiallyMarked ^ toggle;
        var liveCheckbox = FindCheckbox(list, first);
        Assert.Same(source, PresentationSource.FromVisual(liveCheckbox));
        Assert.Equal(expectedMark, first.IsMarked);
        Assert.Equal(expectedMark, liveCheckbox.IsChecked);
        var expectedFocus = focusCheckbox ? (Control)liveCheckbox : path;
        var actualFocus = FocusManager.GetFocusedElement(view);
        Assert.True(ReferenceEquals(expectedFocus, actualFocus),
            $"Expected logical focus on the live {(focusCheckbox ? "same-row checkbox" : "path field")}; " +
            $"checkbox replaced: {!ReferenceEquals(originalCheckbox, liveCheckbox)}, " +
            $"scope points to detached original checkbox: {ReferenceEquals(originalCheckbox, actualFocus) && PresentationSource.FromVisual(originalCheckbox) is null}.");
        Assert.True(expectedFocus.IsFocused);
        Assert.False(view.IsKeyboardFocusWithin);
        Assert.Same(second, list.SelectedItem);
        Assert.Equal(second.FullPath, path.Text);
        Assert.Equal(new[] { first, second }, list.Items.Cast<ManualFileRow>());
        Assert.False(FindCheckbox(list, second).IsChecked);
        Assert.Equal(expectedMark, simulate.IsEnabled);
        if (toggle)
            Assert.Null(model.ManualFiles.Preview);
    });

    private static Task WithManualView(Func<InspectionView, InspectionViewModel, Task> check) => OnSta(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
        var root = Path.Combine(parent, $"manual-focus-{Guid.NewGuid():N}");
        Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparer.OrdinalIgnoreCase);
        var temp = Directory.CreateDirectory(Path.Combine(root, "Temp")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "Workspace")).FullName;
        var settings = Path.Combine(root, "Settings");
        var firstPath = Path.Combine(workspace, "z-first.txt");
        var secondPath = Path.Combine(workspace, "a-second.txt");
        File.WriteAllText(firstPath, "first fixture");
        File.WriteAllText(secondPath, "second fixture");
        var choices = new Queue<string>([firstPath, secondPath]);
        var protection = new ScanProtectionContext(temp, [settings], Path.Combine(settings, "settings.json"));
        var scanner = new WindowsScanner(protection);
        ApprovedRootRegistry Registry() => new(settings, protection);
        var registry = Registry();
        var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
        Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(snapshot, workspace, ScanSettings.Default).Status);

        using var model = new InspectionViewModel(new InspectionScanner(scanner), new ForbiddenPathActions(),
            manualScanner: scanner, pickManualFile: _ => choices.Dequeue());
        model.SetManualFileViewAttached(true);
        using var saved = new ApprovedRootsViewModel(Registry, model, () => null, () => true, () => { });
        await saved.RefreshCommand.ExecuteAsync(null);
        saved.SelectedRow = Assert.Single(saved.Rows);
        Assert.True(saved.UseCommand.CanExecute(null));
        await saved.UseCommand.ExecuteAsync(null);
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(model.PickManualFileCommand.CanExecute(null));
            await model.PickManualFileCommand.ExecuteAsync(null);
        }
        Assert.Equal(new[] { firstPath, secondPath }, model.ManualFiles.Rows.Select(row => row.FullPath));

        using var view = new InspectionView(scanner) { DataContext = model };
        await check(view, model);
    });

    private static HwndSource CreateUnshownSource(InspectionView view) =>
        new(new HwndSourceParameters("Manual file focus test")
        {
            WindowStyle = 0, Width = (int)Viewport.Width, Height = (int)Viewport.Height
        })
        { RootVisual = view };

    private static async Task DrainLayout(FrameworkElement view)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        view.Measure(Viewport.Size);
        view.Arrange(Viewport);
        view.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static CheckBox FindCheckbox(ListBox list, ManualFileRow row)
    {
        var item = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
        var checkbox = Assert.Single(Descendants(item).OfType<CheckBox>(),
            box => AutomationProperties.GetAutomationId(box) == "InspectionManualFileMark");
        Assert.Same(row, checkbox.DataContext);
        Assert.True(checkbox.Focusable && checkbox.IsEnabled);
        return checkbox;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class ForbiddenPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException("Do not use the clipboard.");
        public void OpenFolder(string folder) => throw new InvalidOperationException("Do not invoke the Shell.");
    }
}

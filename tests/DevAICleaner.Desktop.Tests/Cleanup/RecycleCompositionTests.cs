using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Cleanup;

public sealed class RecycleCompositionTests
{
    [Fact]
    public Task RecycleReviewsExactMarkedPathsAndDefaultsToCancelWithoutChangingOtherActions() => OnSta(async () =>
    {
        var parent = Path.GetFullPath(Assert.IsType<string>(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")));
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        Assert.NotEqual(Assert.IsType<string>(Environment.GetEnvironmentVariable("SystemDrive")), drive.Name.TrimEnd('\\'),
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat);
        for (var dir = new DirectoryInfo(parent); dir is not null; dir = dir.Parent)
            Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        var root = Path.Combine(parent, $"recycle-desktop-{Guid.NewGuid():N}");
        Assert.False(Directory.Exists(root));
        var temp = Path.Combine(root, "safe-temp");
        var scope = Directory.CreateDirectory(Path.Combine(temp, "selected")).FullName;
        var prefs = Directory.CreateDirectory(Path.Combine(root, "prefs")).FullName;
        var settings = Path.Combine(prefs, "settings.json");
        WriteNew(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var paths = new[] { Path.Combine(scope, "a.tmp"), Path.Combine(scope, "b.tmp") };
        var neighbor = Path.Combine(scope, "neighbor.bin");
        foreach (var path in paths.Append(neighbor))
        {
            WriteNew(path, "Synthetic " + Path.GetFileName(path));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        }

        CleanupReviewBinding? presented = null;
        var window = MainWindow.CreateForRecycleCleanupFixture(new ScanProtectionContext(temp, [prefs], settings),
            () => new DetectionCatalogStore(prefs), binding => { presented = binding; return false; });
        try
        {
            var tabs = Assert.IsType<TabControl>(window.Content);
            var manualTab = Assert.Single(tabs.Items.OfType<TabItem>(), tab => tab.Content is InspectionView);
            tabs.SelectedItem = manualTab;
            var view = Assert.IsType<InspectionView>(manualTab.Content);
            var editor = Assert.Single(tabs.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<RuleEditorView>());
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            await Dispatcher.Yield(DispatcherPriority.Background);
            var recycle = Find<Button>(view, "InspectionRecycle");
            var permanent = Find<Button>(view, "InspectionPermanentDelete");
            var unavailable = Find<Button>(view, "InspectionRecycleUnavailable");
            var command = Assert.IsType<AsyncRelayCommand>(recycle.Command);
            Assert.Same(model.RecycleCommand, command);
            Assert.Same(model.PermanentDeleteCommand, permanent.Command);
            Assert.NotSame(permanent.Command, recycle.Command);
            Assert.False(recycle.IsDefault);
            Assert.False(recycle.IsEnabled);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(unavailable.Parent).Visibility);

            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([scope]));
            await editor.RefreshAsync();
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            Assert.False(command.CanExecute(null));
            model.SelectVisibleCommand.Execute(null);
            Assert.Equal(2, model.SelectionCount);
            model.Search = Path.GetFileName(paths[0]);
            Assert.Equal(1, model.HiddenSelectionCount);

            await model.SimulateCommand.ExecuteAsync(null);
            Assert.Equal(2, Assert.IsType<SimulationPreview>(model.Preview).CurrentCount);
            Assert.Null(presented);
            Assert.True(recycle.IsEnabled);
            foreach (var size in new[] { new Size(858, 623), new Size(1158, 723) })
            {
                var viewport = new Rect(size);
                view.Measure(size);
                view.Arrange(viewport);
                view.UpdateLayout();
                foreach (var element in new FrameworkElement[] { recycle, permanent, Find<Button>(view, "InspectionSimulate"),
                             Find<TextBlock>(view, "InspectionPreviewSummary"), Find<DataGrid>(view, "InspectionResults") })
                {
                    Assert.True(element.RenderSize.Width > 0 && element.RenderSize.Height > 0);
                    Assert.True(viewport.Contains(element.TransformToAncestor(view).TransformBounds(new Rect(element.RenderSize))));
                }
            }

            await command.ExecuteAsync(null);
            var review = Assert.IsType<CleanupReviewBinding>(presented).Review;
            Assert.Equal(CleanupAction.Recycle, review.Action);
            Assert.Equal("", review.Warning);
            Assert.Equal(scope, Assert.Single(review.EffectiveRoots));
            Assert.Equal(model.ActionRows.Select(row => row.FullPath), review.Entries.Select(row => row.FullPath));
            Assert.Equal(paths, review.Entries.Select(row => row.FullPath).Order(StringComparer.Ordinal));
            Assert.Equal(paths[1], Assert.Single(review.Entries, entry => entry.Hidden).FullPath);
            Assert.Null(model.LastCleanup);
            var dialog = new CleanupConfirmationDialog(new CleanupReviewBinding(review));
            try
            {
                Assert.Equal("Mover a la Papelera", dialog.Title);
                Assert.Equal("Mover a la Papelera", dialog.ActionButton.Content);
                Assert.True(dialog.CancelButton.IsDefault);
                Assert.True(dialog.CancelButton.IsCancel);
                Assert.False(dialog.ActionButton.IsDefault);
                Assert.Same(dialog.CancelButton, FocusManager.GetFocusedElement(dialog));
                Assert.Equal(review.Entries, dialog.Paths.Items.Cast<CleanupReviewEntry>());
            }
            finally { dialog.Close(); }
            foreach (var path in paths.Append(neighbor))
                Assert.Equal("Synthetic " + Path.GetFileName(path), File.ReadAllText(path));
        }
        finally
        {
            window.Close();
            foreach (var path in paths.Append(neighbor).Append(settings).Append(Path.Combine(prefs, "detection-catalog.lock")))
                File.Delete(path);
            Directory.Delete(scope);
            Directory.Delete(temp);
            Directory.Delete(prefs);
            Directory.Delete(root);
        }
    });

    private static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject current)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

    private static async Task OnSta(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await test(); completion.SetResult(); }
                catch (Exception error) { completion.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

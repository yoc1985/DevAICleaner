using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Cleanup;

public sealed class PermanentCleanupCompositionTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("long")]
    [InlineData("locked")]
    [InlineData("changed")]
    [InlineData("cancel")]
    public Task ComposedPermanentCleanupActsOnlyOnOwnedConfirmedRows(string scenario) => OnSta(async () =>
    {
        using var fixture = new Fixture(scenario == "long", scenario == "locked");
        using var guard = new Confirmation(fixture, scenario);
        var window = MainWindow.CreateForPermanentCleanupFixture(fixture.Context,
            () => new DetectionCatalogStore(fixture.Preferences), guard.Review);
        try
        {
            var tabs = Assert.IsType<TabControl>(window.Content);
            var manualTab = Assert.Single(tabs.Items.OfType<TabItem>(), tab => tab.Content is InspectionView);
            var view = Assert.IsType<InspectionView>(manualTab.Content);
            var editor = Assert.Single(tabs.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<RuleEditorView>());
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            tabs.SelectedItem = manualTab;
            await Dispatcher.Yield(DispatcherPriority.Background);
            var permanent = Get<Button>(view, "InspectionPermanentDelete");
            var recycle = Get<Button>(view, "InspectionRecycleUnavailable");
            Assert.False(permanent.IsDefault);
            Assert.False(permanent.IsEnabled);
            Assert.False(recycle.IsEnabled);
            Assert.Null(recycle.Command);
            Assert.Null(model.RecycleCommand);
            Assert.Equal(Visibility.Visible, Assert.IsType<StackPanel>(recycle.Parent).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(Get<Button>(view, "InspectionPermanentDeleteUnavailable").Parent).Visibility);
            var command = Assert.IsType<AsyncRelayCommand>(permanent.Command);

            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([fixture.Scope]));
            Assert.False(model.PrepareScopeCommand.CanExecute(null));
            await editor.RefreshAsync();
            Assert.True(model.PrepareScopeCommand.CanExecute(null));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            Assert.Equal(fixture.Scope, Assert.Single(model.EffectiveScope));
            Assert.False(command.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.StartsWith("Análisis completo.", model.StatusText);
            fixture.AssertCandidates(model.VisibleRows.Select(row => Assert.IsType<CleanItem>(row.Observation.Original)));
            Assert.False(command.CanExecute(null));
            model.SelectVisibleCommand.Execute(null);
            Assert.Equal(fixture.Candidates.Length, model.SelectionCount);

            if (scenario == "ordinary")
            {
                var before = model.ActionRows;
                await model.SimulateCommand.ExecuteAsync(null);
                Assert.Equal(1, Assert.IsType<SimulationPreview>(model.Preview).CurrentCount);
                Assert.Equal(before, model.ActionRows, ReferenceEqualityComparer.Instance);
                Assert.Equal(0, guard.Reviews);
                fixture.AssertAllIntact();
                AssertActionArea(view);
            }
            if (scenario == "locked")
            {
                model.Search = model.ActionRows[0].Name;
                Assert.Equal(2, model.HiddenSelectionCount);
            }

            Assert.True(permanent.IsEnabled);
            Assert.True(command.CanExecute(null));
            await command.ExecuteAsync(null);
            guard.ReleaseLock();
            Assert.Equal(1, guard.Reviews);
            Assert.True(guard.OwnedSetVerified);
            fixture.AssertNeighborIntact();
            if (scenario == "cancel")
            {
                fixture.AssertAllIntact();
                Assert.Null(model.LastCleanup);
                Assert.Single(model.ActionRows);
                return;
            }

            var report = Assert.IsType<CleanupBatchReport>(model.LastCleanup);
            Assert.Equal(guard.Paths, report.Entries.Select(row => row.FullPath));
            Assert.Equal(CleanupAction.PermanentDelete, report.Review.Action);
            switch (scenario)
            {
                case "locked":
                    Assert.Equal(new[] { "Eliminado", "Fallido", "Eliminado" }, report.Entries.Select(row => row.Status));
                    Assert.Contains("en uso", report.Entries[1].Reason);
                    Assert.DoesNotContain("Acceso denegado", report.Entries[1].Reason, StringComparison.OrdinalIgnoreCase);
                    fixture.AssertRemoved(guard.Paths[0]);
                    fixture.AssertIntact(guard.Paths[1]);
                    fixture.AssertRemoved(guard.Paths[2]);
                    Assert.Equal(guard.Paths[1], Assert.Single(model.ActionRows).FullPath);
                    AssertReportDetail(view, report.Entries[1]);
                    break;
                case "changed":
                    var changed = Assert.Single(report.Entries);
                    Assert.Equal("Omitido", changed.Status);
                    Assert.Contains("cambió", changed.Reason);
                    Assert.Equal(Fixture.Payload + Fixture.Edit, File.ReadAllText(changed.FullPath));
                    Assert.Equal(changed.FullPath, Assert.Single(model.ActionRows).FullPath);
                    break;
                default:
                    var deleted = Assert.Single(report.Entries);
                    Assert.Equal("Eliminado", deleted.Status);
                    fixture.AssertRemoved(deleted.FullPath);
                    Assert.Empty(model.ActionRows);
                    Assert.Empty(model.VisibleRows);
                    Assert.Null(model.Preview);
                    AssertReportDetail(view, deleted);
                    break;
            }
        }
        finally { window.Close(); }
    });

    private static void AssertActionArea(InspectionView view)
    {
        foreach (var size in new[] { new Size(858, 623), new Size(1158, 723) })
        {
            var viewport = new Rect(size);
            view.Measure(size);
            view.Arrange(viewport);
            view.UpdateLayout();
            foreach (var id in new[] { "InspectionSimulate", "InspectionRecycleUnavailable",
                         "InspectionPermanentDelete", "InspectionPreviewSummary", "InspectionResults" })
            {
                var element = Get<FrameworkElement>(view, id);
                Assert.True(element.RenderSize.Width > 0 && element.RenderSize.Height > 0);
                Assert.True(viewport.Contains(element.TransformToAncestor(view).TransformBounds(new Rect(element.RenderSize))), id);
            }
        }
    }

    private static void AssertReportDetail(InspectionView view, CleanupOutcome entry)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        var tab = Get<TabItem>(view, "InspectionCleanupReport");
        Assert.True(tab.IsSelected);
        var list = Get<ListBox>(tab, "InspectionCleanupOutcomes");
        list.SelectedItem = entry;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        var detail = Get<TextBox>(tab, "InspectionCleanupOutcomeDetail");
        Assert.Contains(entry.FullPath, detail.Text);
        Assert.Contains(entry.Reason, detail.Text);
    }

    private static T Get<T>(DependencyObject root, string id) where T : FrameworkElement =>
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

    private sealed class Confirmation(Fixture fixture, string scenario) : IDisposable
    {
        private FileStream? blocker;
        internal int Reviews { get; private set; }
        internal bool OwnedSetVerified { get; private set; }
        internal string[] Paths { get; private set; } = [];

        internal bool Review(CleanupReviewBinding binding)
        {
            Reviews++;
            var review = binding.Review;
            Assert.Equal(CleanupAction.PermanentDelete, review.Action);
            Assert.Equal("No se puede deshacer", review.Warning);
            Assert.Equal(CleanMode.General, review.Mode);
            Assert.Equal(fixture.Scope, Assert.Single(review.EffectiveRoots));
            Assert.True(binding.CanConfirm);
            Assert.Equal(scenario == "locked" ? 2 : 0, review.Entries.Count(row => row.Hidden));
            Assert.All(review.Entries, row => Assert.Null(row.Refusal));
            fixture.AssertCandidates(review.Entries.Select(row => row.Original));
            fixture.AssertAllIntact();
            Paths = review.Entries.Select(row => row.FullPath).ToArray();
            OwnedSetVerified = true;
            if (scenario == "locked")
                blocker = File.Open(Paths[1], FileMode.Open, FileAccess.Read, FileShare.None);
            if (scenario == "changed")
                File.AppendAllText(Assert.Single(Paths), Fixture.Edit);
            return scenario != "cancel";
        }

        internal void ReleaseLock()
        {
            blocker?.Dispose();
            blocker = null;
        }
        public void Dispose() => ReleaseLock();
    }

    private sealed class Fixture : IDisposable
    {
        internal const string Payload = "Owned synthetic Desktop test";
        internal const string Edit = " | edit after scan";
        private readonly string root;
        private readonly string temp;
        private readonly string neighbor;
        private readonly HashSet<string> directories = [];
        internal string Scope { get; }
        internal string Preferences { get; }
        internal string[] Candidates { get; }
        internal ScanProtectionContext Context { get; }

        internal Fixture(bool longPath, bool mixed)
        {
            var parent = Path.GetFullPath(Assert.IsType<string>(
                Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")));
            var drive = new DriveInfo(Path.GetPathRoot(parent)!);
            Assert.NotEqual(Assert.IsType<string>(Environment.GetEnvironmentVariable("SystemDrive")),
                drive.Name.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(DriveType.Fixed, drive.DriveType);
            Assert.Equal("NTFS", drive.DriveFormat);
            for (var dir = new DirectoryInfo(parent); dir is not null; dir = dir.Parent)
                Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
            root = Path.Combine(parent, $"permanent-desktop-{Guid.NewGuid():N}");
            Assert.False(Directory.Exists(root));
            temp = Path.Combine(root, "safe-temp");
            Scope = Path.Combine(temp, "selected");
            Preferences = Path.Combine(root, "prefs");
            Directory.CreateDirectory(Scope);
            Directory.CreateDirectory(Preferences);
            var settings = Path.Combine(Preferences, "settings.json");
            using (var stream = new FileStream(settings, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
                writer.Write("""{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            Context = new(temp, [Preferences], settings);
            var path = longPath
                ? Path.Combine(Scope, new string('a', 100), new string('b', 100), "observed.tmp")
                : Path.Combine(Scope, "observed.tmp");
            Assert.Equal(longPath, path.Length > 260);
            Candidates = mixed ? [Path.Combine(Scope, "a.tmp"), Path.Combine(Scope, "b.tmp"), Path.Combine(Scope, "c.tmp")] : [path];
            neighbor = Path.Combine(Scope, "neighbor.bin");
            foreach (var owned in Candidates.Append(neighbor))
                Create(owned);
        }

        private void Create(string path)
        {
            for (var dir = Path.GetDirectoryName(path)!; dir != Scope; dir = Path.GetDirectoryName(dir)!)
                directories.Add(dir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
                writer.Write(Payload);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        }

        internal void AssertCandidates(IEnumerable<CleanItem> originals)
        {
            var items = originals.ToArray();
            Assert.Equal(Candidates.Order(StringComparer.Ordinal), items.Select(item => item.FullPath).Order(StringComparer.Ordinal));
            Assert.All(items, item =>
            {
                Assert.StartsWith(Scope + Path.DirectorySeparatorChar, item.FullPath, StringComparison.Ordinal);
                Assert.Equal(item.FullPath, Path.GetFullPath(item.FullPath));
                Assert.Same(ScanCatalog.Factory.General, item.Rule);
                Assert.Equal(CandidateKind.StaleUserTemporaryFile, item.Kind);
                Assert.Null(item.InspectionReason);
                Assert.False(item.IsDirectory);
            });
        }

        internal void AssertAllIntact() => Assert.All(Candidates.Append(neighbor), AssertIntact);
        internal void AssertNeighborIntact() => AssertIntact(neighbor);
        internal void AssertIntact(string path) => Assert.Equal(Payload, File.ReadAllText(path));
        internal void AssertRemoved(string path)
        {
            Assert.Contains(path, Candidates);
            Assert.Throws<FileNotFoundException>(() => File.GetAttributes(path));
        }

        public void Dispose()
        {
            foreach (var owned in Candidates.Append(neighbor))
                File.Delete(owned);
            foreach (var dir in directories.OrderByDescending(dir => dir.Length))
                Directory.Delete(dir);
            File.Delete(Path.Combine(Preferences, "settings.json"));
            File.Delete(Path.Combine(Preferences, "detection-catalog.lock"));
            Directory.Delete(Scope);
            Directory.Delete(temp);
            Directory.Delete(Preferences);
            Directory.Delete(root);
        }
    }
}

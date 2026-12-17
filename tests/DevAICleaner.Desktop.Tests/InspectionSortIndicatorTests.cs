using System.Collections.Immutable;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionSortIndicatorTests
{
    private const string Keep = "keep_[x]&QA";
    private const string NoMatchTerm = "|no-match|";
    private const string NoMatchMessage = "Ningún resultado coincide con los filtros";
    private const string ResultsStatusId = "InspectionResultsStatus";
    private static readonly Rect Viewport = new(0, 0, 1158, 723);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BytesButtonAndHeaderShareDirectionAcrossFilterReplacements(bool buttonFirst) => OnSta(async () =>
    {
        var root = FixtureRoot("virtual-sort");
        var scanner = new Scanner(root);
        var recycle = new ForbiddenCleanup();
        var delete = new ForbiddenCleanup();
        var confirmations = 0;
        using var view = new InspectionView(scanner, recycle, delete, _ =>
        {
            confirmations++;
            throw new InvalidOperationException("Sorting or filtering cannot request confirmation.");
        });
        using var source = HostUnshown(view);
        Assert.Null(Window.GetWindow(view));
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        var results = Named<DataGrid>("ResultsGrid");
        var bytes = Named<DataGridTextColumn>("ByteColumn");
        var sort = Named<Button>("SortSize");
        var search = Named<TextBox>("SearchBox");
        var marked = Named<DataGrid>("MarkedSelectionGrid");
        var toggle = FindControl<Button>("InspectionToggleItem");
        var glyphMismatches = new List<string>();

        try
        {
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([root]));
            Assert.True(model.AnalyzeCommand.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            await Settle();
            await Mark(0); // Remains visible under the literal filter.
            await Mark(4); // Hidden twin of row 3: identical name and size.

            Check("source", null, 0, 1, 2, 3, 4);
            await Filter(Keep, "unsorted filtered", null, 0, 2, 3);
            await Filter("", "unsorted cleared", null, 0, 1, 2, 3, 4);

            const ListSortDirection asc = ListSortDirection.Ascending, desc = ListSortDirection.Descending;
            await Sort(buttonFirst);
            Check("ascending", asc, 2, 3, 4, 0, 1);
            await Filter(Keep, "ascending filtered", asc, 2, 3, 0);
            await Filter("no matches", "ascending empty", asc);
            await Filter(Keep, "ascending refilled", asc, 2, 3, 0);
            await Filter("", "ascending cleared", asc, 2, 3, 4, 0, 1);

            await Sort(!buttonFirst);
            Check("descending", desc, 1, 0, 3, 4, 2);
            await Filter(Keep, "descending filtered", desc, 0, 3, 2);
            await Filter("no matches", "descending empty", desc);
            await Filter(Keep, "descending refilled", desc, 0, 3, 2);
            await Filter("", "descending cleared", desc, 1, 0, 3, 4, 2);

            // Report all glyph failures without hiding the row, mark or action checks above.
            Assert.True(glyphMismatches.Count == 0, string.Join(Environment.NewLine, glyphMismatches));
        }
        finally
        {
            Assert.Equal(1, scanner.Scans);
            Assert.Equal(0, scanner.Revalidations);
            Assert.Equal(0, confirmations);
            Assert.Equal(0, recycle.Calls);
            Assert.Equal(0, delete.Calls);
            Assert.Null(model.Preview);
            Assert.Null(model.LastCleanup);
            Assert.False(Directory.Exists(root));
            Assert.Null(Window.GetWindow(view));
        }

        async Task Sort(bool viaButton)
        {
            if (viaButton)
                Invoke(sort);
            else
            {
                results.ScrollIntoView(results.Items[0], bytes);
                await Settle();
                var headers = Assert.Single(Visuals(results).OfType<DataGridColumnHeadersPresenter>());
                var peer = Assert.IsType<DataGridColumnHeadersPresenterAutomationPeer>(
                    UIElementAutomationPeer.CreatePeerForElement(headers));
                var header = Assert.Single(peer.GetChildren().OfType<DataGridColumnHeaderItemAutomationPeer>(),
                    child => child.GetName() == (string)bytes.Header);
                InvokePeer(header);
            }
            await Settle();
        }

        async Task Mark(int index)
        {
            results.SelectedItem = Assert.Single(results.Items.Cast<InspectionRow>(),
                row => row.FullPath == scanner.Items[index].FullPath);
            await Settle();
            Invoke(toggle);
            await Settle();
            Assert.True(Assert.IsType<InspectionRow>(results.SelectedItem).IsMarked);
        }

        async Task Filter(string term, string stage, ListSortDirection? direction, params int[] order)
        {
            search.Text = term;
            await Settle();
            Assert.Equal(term, model.Search);
            Check(stage, direction, order);
        }

        void Check(string stage, ListSortDirection? direction, params int[] order)
        {
            var actual = results.Items.Cast<InspectionRow>().ToArray();
            Assert.Equal(order.Select(i => scanner.Items[i].EstimatedBytes), actual.Select(r => r.EstimatedBytes));
            Assert.Equal(order.Select(i => scanner.Items[i].FullPath), actual.Select(r => r.FullPath));
            Assert.Empty(results.Items.SortDescriptions);
            Assert.Equal(direction switch
            {
                ListSortDirection.Ascending => "_Bytes: menor a mayor",
                ListSortDirection.Descending => "_Bytes: mayor a menor",
                _ => "Ordenar por _bytes"
            }, sort.Content);
            if (bytes.SortDirection != direction)
                glyphMismatches.Add($"{stage}: expected {direction?.ToString() ?? "none"}, found {bytes.SortDirection?.ToString() ?? "none"}");

            string[] exactMarks = [scanner.Items[0].FullPath, scanner.Items[4].FullPath];
            var visible = actual.Select(r => r.FullPath).ToArray();
            var marks = marked.Items.Cast<InspectionRow>().ToArray();
            Assert.Equal(exactMarks.Order(), marks.Select(r => r.FullPath).Order());
            Assert.All(marks, r => Assert.True(r.IsMarked));
            Assert.Equal(exactMarks.Except(order.Select(i => scanner.Items[i].FullPath)).Order(),
                marks.Select(r => r.FullPath).Except(visible).Order());
            Assert.Equal(exactMarks.Intersect(visible).Order(),
                actual.Where(r => r.IsMarked).Select(r => r.FullPath).Order());
            Assert.Equal(exactMarks.Length, model.SelectionCount);
            Assert.Equal(exactMarks.Except(visible).Count(), model.HiddenSelectionCount);
            Assert.True(FindControl<Button>("InspectionSimulate").IsEnabled);
            foreach (var id in new[] { "InspectionRecycleUnavailable", "InspectionPermanentDeleteUnavailable" })
            {
                var action = FindControl<Button>(id);
                Assert.False(action.IsEnabled);
                Assert.Null(action.Command);
            }
        }

        T Named<T>(string name) where T : class => Assert.IsType<T>(view.FindName(name));
        T FindControl<T>(string id) where T : Control => Assert.Single(Visuals(view).OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        Task Settle() => SettleView(view);
    });

    [Fact]
    public Task FilteringUpdatesPoliteResultsStatusWithoutMovingSearchFocus() => OnSta(async () =>
    {
        var root = FixtureRoot("filtered-results");
        var scanner = new Scanner(root);
        var recycle = new ForbiddenCleanup();
        var delete = new ForbiddenCleanup();
        var confirmations = 0;
        using var view = new InspectionView(scanner, recycle, delete, _ =>
        {
            confirmations++;
            throw new InvalidOperationException("Filtering cannot request confirmation.");
        });
        using var source = HostUnshown(view);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        var search = Assert.IsType<TextBox>(view.FindName("SearchBox"));
        var results = Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));
        var marked = Assert.IsType<DataGrid>(view.FindName("MarkedSelectionGrid"));
        var bytes = Assert.IsType<DataGridTextColumn>(view.FindName("ByteColumn"));
        var sort = Assert.IsType<Button>(view.FindName("SortSize"));
        var observations = new List<(string Expected, string? Text, string? PeerName,
            AutomationLiveSetting? LiveSetting, bool Focusable, int VisibleCopies, string MarkSummary, int HiddenMarks)>();

        try
        {
            model.Mode = CleanMode.General;
            Assert.True(model.AddRoots([root]));
            Assert.True(model.AnalyzeCommand.CanExecute(null));
            await model.AnalyzeCommand.ExecuteAsync(null);
            await SettleView(view);
            var original = results.Items.Cast<InspectionRow>().ToArray();
            Assert.Equal(scanner.Items.Select(item => item.FullPath), original.Select(row => row.FullPath));

            var toggle = Assert.Single(Visuals(view).OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "InspectionToggleItem");
            foreach (var index in new[] { 0, 4 }) // Row 4 shares its name and size with visible row 3.
            {
                results.SelectedItem = original[index];
                await SettleView(view);
                Invoke(toggle);
                await SettleView(view);
                Assert.True(original[index].IsMarked);
            }

            Invoke(sort);
            await SettleView(view);
            var scope = FocusManager.GetFocusScope(search);
            FocusManager.SetFocusedElement(scope, search);

            Observe("Resultados visibles: 5 de 5", 0, 2, 3, 4, 0, 1);
            await Filter(Keep, "Resultados visibles: 3 de 5", 1, 2, 3, 0);
            await Filter(NoMatchTerm, NoMatchMessage, 2);
            await Filter("", "Resultados visibles: 5 de 5", 0, 2, 3, 4, 0, 1);

            // Check the provider after the full sequence so the expected RED does not
            // prevent the row, mark, sort and focus controls from running.
            foreach (var observation in observations.Skip(1))
                CheckStatus(observation);
            CheckStatus(observations[0]);

            async Task Filter(string term, string expected, int hiddenMarks, params int[] order)
            {
                search.Text = term;
                await SettleView(view);
                Assert.Equal(term, model.Search);
                Observe(expected, hiddenMarks, order);
            }

            void Observe(string expected, int hiddenMarks, params int[] order)
            {
                Assert.Same(search, FocusManager.GetFocusedElement(scope));
                Assert.Equal(ListSortDirection.Ascending, bytes.SortDirection);
                var actual = results.Items.Cast<InspectionRow>().ToArray();
                Assert.Equal(order.Length, actual.Length);
                for (var i = 0; i < order.Length; i++)
                {
                    Assert.Same(original[order[i]], actual[i]);
                    Assert.Equal(order[i] is 0 or 4, actual[i].IsMarked);
                }
                Assert.Equal(new[] { original[0].FullPath, original[4].FullPath }.Order(),
                    marked.Items.Cast<InspectionRow>().Select(row => row.FullPath).Order());
                Assert.Equal(2, model.SelectionCount);
                Assert.Equal(hiddenMarks, model.HiddenSelectionCount);

                var summary = Assert.Single(Visuals(view).OfType<TextBlock>(),
                    line => AutomationProperties.GetAutomationId(line) == "InspectionSelection");
                var status = FindStatus(view);
                var peer = status is null ? null : UIElementAutomationPeer.CreatePeerForElement(status);
                observations.Add((expected, status?.Text, peer?.GetName(), peer?.GetLiveSetting(),
                    status?.Focusable ?? false, Visuals(view).OfType<TextBlock>().Count(line =>
                        line.IsVisible && line.Text == expected), summary.Text, hiddenMarks));
            }
        }
        finally
        {
            Assert.Equal(1, scanner.Scans);
            Assert.Equal(0, scanner.Revalidations);
            Assert.Equal(0, confirmations);
            Assert.Equal(0, recycle.Calls);
            Assert.Equal(0, delete.Calls);
            Assert.Null(model.Preview);
            Assert.Null(model.LastCleanup);
            Assert.False(Directory.Exists(root));
            Assert.Null(Window.GetWindow(view));
        }

        static void CheckStatus((string Expected, string? Text, string? PeerName,
            AutomationLiveSetting? LiveSetting, bool Focusable, int VisibleCopies, string MarkSummary, int HiddenMarks) state)
        {
            Assert.Equal(state.Expected, state.PeerName);
            Assert.Equal(state.Expected, state.Text);
            Assert.Equal(AutomationLiveSetting.Polite, state.LiveSetting);
            Assert.False(state.Focusable);
            Assert.Equal(1, state.VisibleCopies);
            Assert.Equal($"Marcados: 2 ({state.HiddenMarks} fuera del filtro)", state.MarkSummary);
        }
    });

    [Fact]
    public Task NoResultsBeforeOrAfterAnEmptyScanAreNotAFilterMiss() => OnSta(async () =>
    {
        var root = FixtureRoot("empty-results");
        var scanner = new Scanner(root, empty: true);
        using var view = new InspectionView(scanner);
        using var source = HostUnshown(view);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        var search = Assert.IsType<TextBox>(view.FindName("SearchBox"));
        var results = Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));

        await SettleView(view);
        CheckNoData("");
        search.Text = NoMatchTerm;
        await SettleView(view);
        Assert.Equal(0, scanner.Scans);
        CheckNoData(NoMatchTerm);

        model.Mode = CleanMode.General;
        Assert.True(model.AddRoots([root]));
        Assert.True(model.AnalyzeCommand.CanExecute(null));
        await model.AnalyzeCommand.ExecuteAsync(null);
        await SettleView(view);
        Assert.Equal(1, scanner.Scans);
        Assert.StartsWith("Análisis completo.", model.StatusText);
        CheckNoData(NoMatchTerm);
        Assert.Equal(0, scanner.Revalidations);
        Assert.False(Directory.Exists(root));

        void CheckNoData(string term)
        {
            Assert.Equal(term, model.Search);
            Assert.Empty(results.Items);
            Assert.DoesNotContain(Visuals(view).OfType<TextBlock>(),
                line => line.IsVisible && line.Text == NoMatchMessage);
            var status = FindStatus(view);
            if (status is not null)
            {
                Assert.NotEqual(NoMatchMessage, status.Text);
                Assert.NotEqual(NoMatchMessage, UIElementAutomationPeer.CreatePeerForElement(status)?.GetName());
            }
        }
    });

    private static TextBlock? FindStatus(InspectionView view) => Visuals(view).OfType<TextBlock>()
        .SingleOrDefault(line => AutomationProperties.GetAutomationId(line) == ResultsStatusId);

    private static string FixtureRoot(string scenario)
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
        return Path.Combine(parent, $"{scenario}-{Guid.NewGuid():N}");
    }

    private static HwndSource HostUnshown(InspectionView view) =>
        new(new HwndSourceParameters("Unshown inspection sort test")
        {
            WindowStyle = 0, Width = (int)Viewport.Width, Height = (int)Viewport.Height
        }) { RootVisual = view };

    private static async Task SettleView(InspectionView view)
    {
        view.Measure(Viewport.Size);
        view.Arrange(Viewport);
        await view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void Invoke(Button button)
    {
        Assert.True(button.IsEnabled);
        InvokePeer(Assert.IsType<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(button)));
    }

    private static void InvokePeer(AutomationPeer peer) =>
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Visuals(child))
                yield return nested;
        }
    }

    private static Task OnSta(Func<Task> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Exception? failure = null;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await check(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
            if (failure is null)
                completion.SetResult();
            else
                completion.SetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Scanner(string root, bool empty = false) : IReadOnlyScanner
    {
        internal ImmutableArray<CleanItem> Items { get; } = empty ? [] :
        [
            Item(root, Keep, 0, 100),
            Item(root, "omit", 1, 8_000_000_000),
            Item(root, Keep, 2, 2),
            Item(root, Keep, 3, 10),
            Item(root, "omit", 4, 10)
        ];
        internal int Scans { get; private set; }
        internal int Revalidations { get; private set; }

        public Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken,
            IProgress<ScanProgress>? progress)
        {
            Scans++;
            Assert.Equal(root, Assert.Single(request.Roots));
            return Task.FromResult(Construct<ScanResult>(ScanStatus.Complete, Items,
                ImmutableDictionary<SkipReason, int>.Empty, new ScanProgress(Items.Length, Items.Length, TimeSpan.Zero),
                Items.Sum(i => i.EstimatedBytes)));
        }

        public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, CleanItem item,
            CancellationToken cancellationToken)
        {
            Revalidations++;
            throw new InvalidOperationException("Sorting or filtering cannot revalidate a file.");
        }

        private static CleanItem Item(string root, string group, int index, long bytes) =>
            Construct<CleanItem>(Path.Combine(root, group, $"row-{index}", "same-name.tmp"), ScanCatalog.Factory.General,
                CandidateKind.StaleUserTemporaryFile, new FileIdentity(new Guid(1, 0, 0, new byte[8]), 37,
                    new Guid(index + 1, 0, 0, new byte[8])), bytes, DateTimeOffset.UnixEpoch, $"row-{index}", null, false);

        // Reflection constructs only the synthetic scanner output, never view state or events.
        private static T Construct<T>(params object?[] values) =>
            (T)Assert.Single(typeof(T).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic),
                ctor => ctor.GetParameters().Length == values.Length).Invoke(values);
    }

    private sealed class ForbiddenCleanup : IManualCleanupOperation
    {
        internal int Calls { get; private set; }
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => throw Unexpected();
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission)
            => throw Unexpected();

        private Exception Unexpected()
        {
            Calls++;
            return new InvalidOperationException("Sorting or filtering cannot access cleanup.");
        }
    }
}

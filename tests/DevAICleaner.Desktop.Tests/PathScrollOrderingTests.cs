using System.IO;
using System.Reflection;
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

public sealed class PathScrollOrderingTests
{
    private static readonly Rect Viewport = new(0, 0, 818, 600);

    [Fact]
    public Task LaterAccessibleScrollSurvivesSamePathTabTransition() => InspectionPathReviewTests.OnSta(async () =>
    {
        using var scan = await Scan.Create();
        var path = scan.Path;
        var original = path.Text;
        var scroll = WrapScrollProvider(path);
        Assert.True(scroll.VerticallyScrollable);

        // The real provider can reach either endpoint without a transition.
        SetVerticalPercent(scroll, 100);
        await scan.Settle();
        AssertAtEnd(path);
        SetVerticalPercent(scroll, 0);
        await scan.Settle();
        Assert.Equal(0, path.VerticalOffset);

        AccessKeyManager.ProcessKey(scan.Host, "F", isMultiple: false);
        var scope = FocusManager.GetFocusScope(path);
        Assert.Same(path, FocusManager.GetFocusedElement(scope));
        path.Select(6, 12);
        var selection = path.SelectedText;
        Assert.True(ApplicationCommands.Copy.CanExecute(null, path));
        await scan.Settle();
        Assert.Equal(0, path.VerticalOffset);

        var dispatcher = path.Dispatcher;
        var posted = new TaskCompletionSource<DispatcherOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var inProvider = new ThreadLocal<bool>();
        DispatcherOperation? providerOperation = null;
        var providerStarted = false;
        DispatcherHookEventHandler onPosted = (_, e) =>
        {
            if (inProvider.Value && e.Operation.Priority == DispatcherPriority.Send)
                posted.TrySetResult(e.Operation);
        };
        DispatcherHookEventHandler onStarted = (_, e) =>
            providerStarted |= ReferenceEquals(e.Operation, providerOperation);
        dispatcher.Hooks.OperationStarted += onStarted;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                scan.SwitchToSimulation();
                Assert.Equal(original, path.Text);
                // The existing tab binding can transiently clear selection, including on base.
                // Restore it before the scroll to isolate the provider's effect on selection.
                path.Select(6, 12);
                dispatcher.Hooks.OperationPosted += onPosted;
                try
                {
                    var call = Task.Run(() =>
                    {
                        inProvider.Value = true;
                        SetVerticalPercent(scroll, 100);
                    });
                    // Hold this turn only until the real wrapper posts its Send. Detect
                    // an early provider failure separately from a missing checkpoint.
                    if (Task.WaitAny([posted.Task, call], TimeSpan.FromSeconds(4)) == 1)
                        call.GetAwaiter().GetResult();
                    Assert.True(posted.Task.IsCompletedSuccessfully, "The real Scroll provider did not post Send.");
                    providerOperation = posted.Task.Result;
                    Assert.Equal(DispatcherOperationStatus.Pending, providerOperation.Status);
                    return call;
                }
                finally { dispatcher.Hooks.OperationPosted -= onPosted; }
            }, DispatcherPriority.Input).Task.Unwrap();
            await scan.Settle();
        }
        finally { dispatcher.Hooks.OperationStarted -= onStarted; }

        Assert.True(providerStarted);
        Assert.Equal(original, path.Text);
        Assert.Equal(selection, path.SelectedText);
        Assert.Equal(6, path.SelectionStart);
        Assert.Equal(12, path.SelectionLength);
        Assert.True(ApplicationCommands.Copy.CanExecute(null, path));
        Assert.Same(path, FocusManager.GetFocusedElement(scope));
        scan.AssertInvariants();
        AssertAtEnd(path);
    });

    [Fact]
    public Task IdleSamePathTabTransitionStillResetsToStart() => InspectionPathReviewTests.OnSta(async () =>
    {
        using var scan = await Scan.Create();
        var original = scan.Path.Text;
        EndButtonProvider(scan).Invoke();
        await scan.Settle();
        AssertAtEnd(scan.Path);

        scan.SwitchToSimulation();
        await scan.Settle();
        Assert.Equal(original, scan.Path.Text);
        Assert.Equal(0, scan.Path.VerticalOffset);
        Assert.Equal(0, scan.Path.GetFirstVisibleLineIndex());
        scan.AssertInvariants();
    });

    [Fact]
    public Task RoutedEndButtonInvokedAfterTransitionStillReachesEnd() => InspectionPathReviewTests.OnSta(async () =>
    {
        using var scan = await Scan.Create();
        var original = scan.Path.Text;
        var invoke = EndButtonProvider(scan);
        var dispatcher = scan.View.Dispatcher;
        var order = new List<string>();
        scan.EndButton.Click += (_, _) => order.Add("routed Click");
        await dispatcher.InvokeAsync(() =>
        {
            scan.SwitchToSimulation();
            Assert.Equal(original, scan.Path.Text);
            DispatcherHookEventHandler onPosted = (_, e) => order.Add($"Invoke posted {e.Operation.Priority}");
            dispatcher.Hooks.OperationPosted += onPosted;
            try { invoke.Invoke(); }
            finally { dispatcher.Hooks.OperationPosted -= onPosted; }
            order.Add("transition turn returning");
        }, DispatcherPriority.Input);
        await scan.Settle();
        Assert.Equal(["Invoke posted Input", "transition turn returning", "routed Click"], order);
        Assert.Equal(original, scan.Path.Text);
        AssertAtEnd(scan.Path);
        scan.AssertInvariants();
    });

    private static IScrollProvider WrapScrollProvider(TextBox path)
    {
        var peer = Assert.IsType<TextBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(path));
        var pattern = Assert.IsAssignableFrom<IScrollProvider>(peer.GetPattern(PatternInterface.Scroll));
        // A hidden HwndSource has no connected UIA fragment. Use the actual WPF
        // runtime wrapper for this peer/pattern, without UIA discovery or fake dispatch.
        var wrapper = typeof(AutomationPeer).Assembly.GetType("MS.Internal.Automation.ScrollProviderWrapper", throwOnError: true)!;
        var wrap = wrapper.GetMethod("Wrap", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(wrap);
        var provider = Assert.IsAssignableFrom<IScrollProvider>(wrap.Invoke(null, [peer, pattern]));
        Assert.Equal(wrapper, provider.GetType());
        return provider;
    }

    private static void SetVerticalPercent(IScrollProvider scroll, double percent) =>
        scroll.SetScrollPercent(ScrollPatternIdentifiers.NoScroll, percent);

    private static IInvokeProvider EndButtonProvider(Scan scan)
    {
        var peer = Assert.IsType<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(scan.EndButton));
        return Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
    }

    private static void AssertAtEnd(TextBox path)
    {
        Assert.True(path.LineCount > 1);
        var line = path.GetLastVisibleLineIndex();
        Assert.True(path.VerticalOffset > 0 && line == path.LineCount - 1,
            $"Expected the last line; offset {path.VerticalOffset:R}, last visible line {line}, line count {path.LineCount}.");
    }

    private sealed class Scan : IDisposable
    {
        private const string Payload = "Synthetic path-scroll ordering fixture.";
        private readonly string[] files;
        private readonly List<int> activationMessages = [];
        private readonly HwndSourceHook activationHook;
        private SimulationPreview? preview;

        private Scan(string temp, string settings, string[] files)
        {
            this.files = files;
            View = new InspectionView(new WindowsScanner(new ScanProtectionContext(temp, [], settings)));
            activationHook = ObserveActivation;
            Host = new HwndSource(new HwndSourceParameters("Path ordering test", (int)Viewport.Width, (int)Viewport.Height)
            {
                WindowStyle = 0,                  // no WS_VISIBLE
                ExtendedWindowStyle = 0x08000000, // WS_EX_NOACTIVATE
                HwndSourceHook = activationHook
            }) { RootVisual = View };
        }

        internal InspectionView View { get; }
        internal HwndSource Host { get; }
        internal TextBox Path => Named<TextBox>("SelectedRowPath");
        internal Button EndButton => Named<Button>("SelectedRowPathEnd");
        private InspectionViewModel Model => Assert.IsType<InspectionViewModel>(View.DataContext);
        private TabControl Tabs => Named<TabControl>("DetailsTabs");
        private TabItem Marked => Named<TabItem>("MarkedSelectionTab");
        private TabItem Simulation => Named<TabItem>("SimulationDetailTab");

        private T Named<T>(string name) => Assert.IsType<T>(View.FindName(name));

        internal static async Task<Scan> Create()
        {
            var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
                ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent.");
            var root = System.IO.Path.Combine(parent, $"order-{Guid.NewGuid():N}");
            var temp = System.IO.Path.Combine(root, "temp");
            var scope = System.IO.Path.Combine(temp, "selected");
            var folder = scope;
            for (var i = 0; i < 6; i++)
                folder = System.IO.Path.Combine(folder, new string('M', 125));
            Directory.CreateDirectory(folder);
            var files = new[] { "one_sigma.tmp", "two_delta.tmp" }
                .Select(file => System.IO.Path.Combine(folder, file)).ToArray();
            foreach (var file in files)
            {
                File.WriteAllText(file, Payload);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-4));
            }
            var settings = System.IO.Path.Combine(root, "prefs.json");
            File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            var scan = new Scan(temp, settings, files);
            try
            {
                var model = scan.Model;
                model.Mode = CleanMode.General;
                Assert.True(model.AddRoots([scope]));
                Assert.True(model.PrepareScopeCommand.CanExecute(null));
                await model.PrepareScopeCommand.ExecuteAsync(null);
                Assert.True(model.AnalyzeCommand.CanExecute(null));
                await model.AnalyzeCommand.ExecuteAsync(null);
                Assert.Equal(files, model.VisibleRows.Select(row => row.FullPath).Order());
                model.SelectVisibleCommand.Execute(null);
                Assert.True(model.SimulateCommand.CanExecute(null));
                await model.SimulateCommand.ExecuteAsync(null);
                scan.preview = Assert.IsType<SimulationPreview>(model.Preview);
                Assert.Equal(2, scan.preview.CurrentCount);
                scan.Tabs.SelectedItem = scan.Marked;
                await scan.Settle();
                Assert.Empty(scan.Path.Text);
                var markedGrid = Assert.IsType<DataGrid>(scan.Marked.Content);
                var simulationGrid = Assert.IsType<DataGrid>(scan.Simulation.Content);
                markedGrid.SelectedItem = markedGrid.Items.Cast<InspectionRow>().Single(row => row.FullPath == files[0]);
                simulationGrid.SelectedItem = simulationGrid.Items.Cast<SimulationEntry>().Single(row => row.FullPath == files[0]);
                await scan.Settle();
                Assert.Equal(files[0], scan.Path.Text);
                return scan;
            }
            catch { scan.Dispose(); throw; }
        }

        internal void SwitchToSimulation() => Tabs.SelectedItem = Simulation;

        internal async Task Settle()
        {
            View.Measure(Viewport.Size);
            View.Arrange(Viewport);
            View.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            View.UpdateLayout();
        }

        internal void AssertInvariants()
        {
            Assert.Empty(activationMessages);
            Assert.False(View.IsKeyboardFocusWithin);
            Assert.Equal(2, Model.SelectionCount);
            Assert.All(Model.ActionRows, row => Assert.True(row.IsMarked));
            Assert.Same(preview, Model.Preview);
            Assert.All(files, file => Assert.Equal(Payload, File.ReadAllText(file)));
        }

        private nint ObserveActivation(nint hwnd, int message, nint wparam, nint lparam, ref bool handled)
        {
            if ((message == 0x0006 && (wparam.ToInt64() & 0xFFFF) != 0) || message == 0x0007)
                activationMessages.Add(message); // WM_ACTIVATE (not WA_INACTIVE) or WM_SETFOCUS
            return 0;
        }

        public void Dispose()
        {
            Host.Dispose();
            GC.KeepAlive(activationHook);
            View.Dispose();
        }
    }
}

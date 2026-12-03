using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.RuleEditor;

namespace DevAICleaner.Desktop.Tests.RuleEditor;

public sealed class RuleEditorViewTests
{
    [Fact]
    public async Task UnshownViewHasNamedKeyboardControlsAndDoesNotLoadUntilRequested()
    {
        using var fixture = new RuleEditorTests.Fixture();
        await OnSta(async () =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            using var workerCanReturn = new ManualResetEventSlim();
            var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var view = new RuleEditorView(() =>
            {
                workerEntered.TrySetResult(Environment.CurrentManagedThreadId);
                Assert.True(workerCanReturn.Wait(TimeSpan.FromSeconds(5)));
                return fixture.Store;
            });
            List<RuleEditorChange> events = [];
            view.PreferencesChanged += (_, args) =>
            {
                Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
                Assert.Null(view.AvailableSnapshot);
                events.Add(args.Kind);
            };
            var reload = Find<Button>(view, "RuleEditorReload");
            var rows = Find<ListBox>(view, "RuleEditorRows");
            var add = Find<Button>(view, "RuleEditorAdd");
            var kind = Find<ComboBox>(view, "RuleEditorKind");
            var target = Find<TextBox>(view, "RuleEditorTarget");
            var picker = Find<Button>(view, "RuleEditorPickFolder");
            var save = Find<Button>(view, "RuleEditorSave");
            Assert.False(workerEntered.Task.IsCompleted);
            Assert.Empty(rows.Items);
            Assert.False(save.IsEnabled);
            Assert.True(reload.IsEnabled);
            var controls = new Control[] { reload, rows, add, kind, target, picker, save };
            Assert.Equal(controls.OrderBy(control => control.TabIndex).DistinctBy(control => control.TabIndex), controls);
            Assert.All(controls, control =>
            {
                Assert.NotEmpty(AutomationProperties.GetName(control));
                Assert.True(control.Focusable);
                Assert.True(control.IsTabStop);
            });

            // An unshown tree applies its initial bindings when the dispatcher next runs.
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(workerEntered.Task.IsCompleted);
            var loading = view.RefreshAsync();
            Assert.Equal(new[] { RuleEditorChange.Checking }, events);
            Assert.False(save.IsEnabled);
            Assert.False(reload.IsEnabled);
            try
            {
                Assert.NotEqual(uiThread, await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(loading.IsCompleted);
            }
            finally { workerCanReturn.Set(); }
            await loading;
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(new[] { RuleEditorChange.Checking, RuleEditorChange.Refreshed }, events);
            Assert.NotNull(view.AvailableSnapshot);
            Assert.Equal(2, rows.Items.Count);
            Assert.Equal(0, rows.SelectedIndex);
            Assert.False(picker.IsEnabled);
            rows.SelectedIndex = 1;
            Assert.Equal("*.tmp", target.Text);
            var preview = Find<Button>(view, "RuleEditorPreview");
            var previewResult = Find<TextBlock>(view, "RuleEditorPreviewResult");
            preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("no autoriza el borrado", previewResult.Text);
            kind.SelectedValue = RuleMatchKind.DirectoryRoot;
            Assert.True(picker.IsEnabled);
            Assert.Empty(previewResult.Text);
            target.Text = "";

            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("Regla 2:", Find<TextBlock>(view, "RuleEditorError").Text);
            Assert.Equal(AutomationLiveSetting.Assertive,
                AutomationProperties.GetLiveSetting(Find<TextBlock>(view, "RuleEditorError")));
            Assert.Equal(1, rows.SelectedIndex);

            var saved = new TaskCompletionSource<RuleEditorPreferencesEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.PreferencesChanged += (_, args) =>
            {
                if (args.Kind is RuleEditorChange.Saved or RuleEditorChange.Failed)
                    saved.TrySetResult(args);
            };
            target.Text = @"C:\SoloEjemplo";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var change = await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RuleEditorChange.Saved, change.Kind);
            Assert.Equal(@"C:\SoloEjemplo", fixture.Read().Catalog.Rules[1].Definition.Target);
            Assert.Equal(new[] { RuleEditorChange.Checking, RuleEditorChange.Refreshed, RuleEditorChange.Checking,
                RuleEditorChange.Saved }, events);
        });
    }

    [Fact]
    public async Task FolderPickerRequiresTheOwningWindowAndOnlyEditsTheDraft()
    {
        using var fixture = new RuleEditorTests.Fixture();
        await OnSta(async () =>
        {
            Window? seen = null;
            string? reply = null;
            var view = new RuleEditorView(() => fixture.Store, owner => { seen = owner; return reply; });
            await view.RefreshAsync();
            var picker = Find<Button>(view, "RuleEditorPickFolder");
            var kind = Find<ComboBox>(view, "RuleEditorKind");
            var target = Find<TextBox>(view, "RuleEditorTarget");
            kind.SelectedValue = RuleMatchKind.DirectoryRoot;
            target.Text = @"C:\Escrita";
            picker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(seen);
            var owner = new Window { Content = view };
            try
            {
                picker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(owner, seen);
                Assert.Equal(@"C:\Escrita", target.Text);
                reply = @"C:\Elegida";
                picker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(reply, target.Text);
                Assert.Equal("obj", view.AvailableSnapshot!.Catalog.Rules[0].Definition.Target);
            }
            finally { owner.Close(); }
        });
    }

    private static async Task OnSta(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await action(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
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
}

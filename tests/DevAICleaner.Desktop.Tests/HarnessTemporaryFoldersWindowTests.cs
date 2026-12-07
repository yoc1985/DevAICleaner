using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class HarnessTemporaryFoldersWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 1, 2, 3, TimeSpan.Zero);
    private const string Root = @"D:\fixture\tool-temporaries";
    private const string Match = Root + @"\old tree";

    [Fact]
    public Task StartsWithEditableUtcCutoffAndPublishesOnlyExactReadOnlyPaths() => OnSta(async () =>
    {
        var calls = 0;
        var window = new HarnessTemporaryFoldersWindow((root, cutoff, _, _) =>
        {
            calls++;
            Assert.Equal(Root, root);
            Assert.Equal(Now.AddDays(-1), cutoff);
            return Task.FromResult(Matching());
        }, () => ScanSettings.Default, Now);
        try
        {
            var date = Find<TextBox>(window, "CutoffDate");
            var time = Find<TextBox>(window, "CutoffTime");
            Assert.Equal("2026-12-07", date.Text);
            Assert.Equal("01:02:03", time.Text);
            Assert.False(date.IsReadOnly || time.IsReadOnly);
            Assert.False(Find<Button>(window, "SearchButton").IsEnabled);
            var grid = Find<DataGrid>(window, "ResultGrid");
            Assert.True(grid.IsReadOnly);
            Assert.Empty(grid.Items);
            Assert.Equal(0, calls);

            window.SelectRoot(Root);
            date.Text = "2026-02-30";
            await window.SearchAsync();
            Assert.Equal(0, calls);
            Assert.Contains("AAAA-MM-DD", Find<TextBlock>(window, "SearchStatus").Text);
            date.Text = "2026-12-07";
            await window.SearchAsync();
            Assert.Equal(Match, Assert.IsType<HarnessTemporaryFolder>(Assert.Single(grid.Items)).FullPath);
            Assert.Equal(nameof(HarnessTemporaryFolder.FullPath), Assert.IsType<System.Windows.Data.Binding>(
                Assert.IsType<DataGridTextColumn>(grid.Columns[0]).Binding).Path.Path);
            time.Text = "00:00:00";
            Assert.Empty(grid.Items);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("cutoff")]
    [InlineData("root")]
    [InlineData("cancel")]
    [InlineData("replace")]
    [InlineData("close")]
    public Task RetiredSearchCannotPublishEvenIfTheScannerReturns(string action) => OnSta(async () =>
    {
        var first = new TaskCompletionSource<HarnessTemporaryFolderResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        var calls = 0;
        var window = new HarnessTemporaryFoldersWindow((_, _, _, token) =>
        {
            if (++calls != 1)
                return Task.FromResult(new HarnessTemporaryFolderResult(ScanStatus.Complete, [], 0));
            observed = token;
            return first.Task;
        }, () => ScanSettings.Default, Now);
        try
        {
            window.SelectRoot(Root);
            var pending = window.SearchAsync();
            Assert.True(observed.CanBeCanceled);
            switch (action)
            {
                case "cutoff": Find<TextBox>(window, "CutoffTime").Text = "17:00:00"; break;
                case "root": window.SelectRoot(Root + "-replacement"); break;
                case "cancel": Find<Button>(window, "CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); break;
                case "replace": await window.SearchAsync(); break;
                case "close": window.Close(); break;
            }
            Assert.True(observed.IsCancellationRequested);
            var status = Find<TextBlock>(window, "SearchStatus").Text;
            first.SetResult(Matching());
            await pending;
            Assert.Empty(Find<DataGrid>(window, "ResultGrid").Items);
            Assert.Equal(status, Find<TextBlock>(window, "SearchStatus").Text);
        }
        finally { if (action != "close") window.Close(); }
    });

    private static HarnessTemporaryFolderResult Matching() =>
        new(ScanStatus.Complete, [new(Match, Now.AddDays(-2), 1)], 0);

    private static T Find<T>(Window window, string name) => Assert.IsType<T>(window.FindName(name));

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
}

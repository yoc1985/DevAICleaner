using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task EnabledOnlyByExplicitLocalGesture() => OnSta(async dispatcher =>
    {
        var scanner = new Scanner();
        using var endpoint = new Endpoint();
        var opens = 0;
        var settingsReads = 0;
        using var access = new AgentAccessService(dispatcher, scanner, () => { settingsReads++; return ScanSettings.Default; },
            () => { opens++; return endpoint; }, TimeProvider.System);
        Assert.False(access.IsEnabled);
        Assert.Equal(0, opens);
        Assert.Equal(0, settingsReads);
        Assert.Equal(0, scanner.Binds);
        Assert.True(await access.EnableAsync(Roots));
        Assert.True(access.IsEnabled);
        Assert.Equal(1, opens);
        Assert.Equal(1, scanner.Binds);
    });

    private static AgentRootSelection[] Roots =>
        [new(@"Q:\SyntheticShare", "Área de revisión", [CleanMode.AiDev])];

    private static async Task OnSta(Func<Dispatcher, Task> test)
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            try { Dispatcher.Run(); }
            finally { stopped.TrySetResult(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await dispatcher.InvokeAsync(() => test(dispatcher)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}

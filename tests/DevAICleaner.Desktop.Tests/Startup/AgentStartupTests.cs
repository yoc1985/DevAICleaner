using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DevAICleaner.Desktop.Tests.Startup;

public sealed class AgentStartupTests
{
    [Fact]
    public async Task StartupSelectsAgentAccessWithoutDraftOrActivePermissions()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow();
                try
                {
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    var tabs = Assert.IsType<TabControl>(window.Content);
                    var selected = Assert.IsType<TabItem>(tabs.SelectedItem);
                    Assert.Equal("AgentAccessTab", AutomationProperties.GetAutomationId(selected));
                    var panel = Assert.IsAssignableFrom<UserControl>(selected.Content);
                    Assert.Equal("Acceso deshabilitado.", Find<TextBlock>(panel, "StatusText").Text);
                    Assert.Empty(Find<ListBox>(panel, "DraftRoots").Items);
                    Assert.Empty(Find<ListBox>(panel, "SharedRoots").Items);
                    Assert.Equal(Visibility.Collapsed, Find<GroupBox>(panel, "Consent").Visibility);
                    Assert.Equal(Visibility.Collapsed, Find<GroupBox>(panel, "ActiveScope").Visibility);
                }
                finally { window.Close(); }
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static T Find<T>(FrameworkElement view, string name) where T : FrameworkElement =>
        Assert.IsType<T>(view.FindName(name));
}

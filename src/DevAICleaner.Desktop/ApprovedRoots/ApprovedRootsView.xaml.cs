using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.ApprovedRoots;

public partial class ApprovedRootsView : UserControl, IDisposable
{
    private readonly ApprovedRootsViewModel model;
    private bool closed;

    internal ApprovedRootsView(Func<ApprovedRootRegistry> registry, InspectionViewModel inspection,
        Func<bool> ownsView, Action showInspection, Func<string?>? pick = null)
    {
        InitializeComponent();
        model = new(registry, inspection, pick ?? ChooseFolder,
            () => !closed && ownsView() && ReferenceEquals(DataContext, model), showInspection);
        DataContext = model;
        model.PropertyChanged += ReportStatus;
        DataContextChanged += OnContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private string? ChooseFolder()
    {
        if (!IsVisible || Window.GetWindow(this) is not { } owner)
            return null;
        var dialog = new OpenFolderDialog
        {
            Title = "Elija una carpeta para aprobar después",
            Multiselect = false,
            AddToRecent = false,
            DereferenceLinks = false
        };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (model.RefreshCommand.CanExecute(null))
            await model.RefreshCommand.ExecuteAsync(null);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => model.RetireView();

    private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs args) => model.RetireView();

    internal void RetireView() => model.RetireView();

    private void ReportStatus(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ApprovedRootsViewModel.StatusText) && IsVisible &&
            ReferenceEquals(DataContext, model) && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            var status = model.StatusText;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!closed && IsVisible && ReferenceEquals(DataContext, model) && model.StatusText == status)
                    UIElementAutomationPeer.CreatePeerForElement(StatusLine)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });
        }
    }

    public void Dispose()
    {
        Dispatcher.VerifyAccess();
        if (closed)
            return;
        closed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        DataContextChanged -= OnContextChanged;
        model.PropertyChanged -= ReportStatus;
        model.Dispose();
    }
}

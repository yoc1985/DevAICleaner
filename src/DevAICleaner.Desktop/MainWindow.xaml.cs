using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var scanner = new WindowsScanner();
        var inspection = new InspectionView(scanner);

        if (inspection.DataContext is not InspectionViewModel model)
        {
            Content = inspection;
            Closed += (_, _) => inspection.Dispose();
            return;
        }

        var agent = new AgentAccessView(scanner, () =>
        {
            Dispatcher.VerifyAccess();
            if (!ReferenceEquals(inspection.DataContext, model))
                throw new InvalidOperationException("Session protections are unavailable.");
            return model.SessionSettings;
        });
        var tabs = new TabControl();
        var manualTab = new TabItem { Header = "_Inspección manual", Content = inspection };
        var agentTab = new TabItem { Header = "_Acceso de agente", Content = agent };
        AutomationProperties.SetAutomationId(agentTab, "AgentAccessTab");
        AutomationProperties.SetHelpText(agentTab, "Cambiar de pestaña revoca el acceso del agente.");
        tabs.Items.Add(manualTab);
        tabs.Items.Add(agentTab);
        tabs.SelectedItem = agentTab;
        Content = tabs;

        model.PropertyChanged += OnInspectionChanged;
        inspection.DataContextChanged += OnInspectionContextChanged;
        Closed += (_, _) =>
        {
            model.PropertyChanged -= OnInspectionChanged;
            inspection.DataContextChanged -= OnInspectionContextChanged;
            agent.Dispose();
            inspection.Dispose();
        };

        void OnInspectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(InspectionViewModel.ProtectedPaths))
                agent.InvalidateProtections();
        }

        void OnInspectionContextChanged(object sender, DependencyPropertyChangedEventArgs args) =>
            agent.InvalidateProtections();
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() : this(new WindowsScanner(), DetectionCatalogStore.ForCurrentUser,
        testPresenter: null, includeRecycle: true) { }

    internal static MainWindow CreateForPermanentCleanupFixture(ScanProtectionContext fixture,
        Func<DetectionCatalogStore> createStore, Func<CleanupReviewBinding, bool> testPresenter) =>
        new(WindowsScanner.CreateIsolatedPermanentScanner(fixture, TimeProvider.System), createStore,
            testPresenter, includeRecycle: false);

    internal static MainWindow CreateForRecycleCleanupFixture(ScanProtectionContext fixture,
        Func<DetectionCatalogStore> createStore, Func<CleanupReviewBinding, bool> testPresenter) =>
        new(WindowsScanner.CreateIsolatedPermanentScanner(fixture, TimeProvider.System), createStore,
            testPresenter, includeRecycle: true);

    private MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore,
        Func<CleanupReviewBinding, bool>? testPresenter, bool includeRecycle)
        : this(scanner, createStore, source => new InspectionView(source,
            recycle: includeRecycle ? new RecycleCleanupOperation(source) : null,
            permanentDelete: new PermanentCleanupOperation(source), testPresenter)) { }

    internal MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore)
        : this(scanner, createStore, source => new InspectionView(source)) { }

    private MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore,
        Func<WindowsScanner, InspectionView> createInspection)
    {
        InitializeComponent();
        var inspection = createInspection(scanner);

        if (inspection.DataContext is not InspectionViewModel model)
        {
            Content = inspection;
            Closed += (_, _) => inspection.Dispose();
            return;
        }

        var editor = new RuleEditorView(createStore);
        var preferences = new InspectionPreferences(createStore);
        var agent = new AgentAccessView(scanner, () =>
        {
            Dispatcher.VerifyAccess();
            if (!ReferenceEquals(inspection.DataContext, model))
                throw new InvalidOperationException("Session protections are unavailable.");
            return preferences.AgentSettings(model.SessionSettings);
        }, preferences.CheckAsync);
        model.BindPreferences(preferences);
        preferences.Changed += OnPreferencesChanged;
        editor.PreferencesChanged += OnEditorPreferencesChanged;
        var tabs = new TabControl();
        var manualTab = new TabItem { Header = "_Inspección manual", Content = inspection };
        var agentTab = new TabItem { Header = "_Acceso de agente", Content = agent };
        var editorTab = new TabItem { Header = "_Rutas y reglas de búsqueda", Content = editor };
        AutomationProperties.SetAutomationId(editorTab, "RuleEditorTab");
        AutomationProperties.SetAutomationId(agentTab, "AgentAccessTab");
        AutomationProperties.SetHelpText(agentTab, "Cambiar de pestaña revoca el acceso del agente.");
        tabs.Items.Add(manualTab);
        tabs.Items.Add(agentTab);
        tabs.Items.Add(editorTab);
        tabs.SelectedItem = agentTab;
        Content = tabs;

        model.PropertyChanged += OnInspectionChanged;
        inspection.DataContextChanged += OnInspectionContextChanged;
        Closed += (_, _) =>
        {
            model.PropertyChanged -= OnInspectionChanged;
            inspection.DataContextChanged -= OnInspectionContextChanged;
            editor.PreferencesChanged -= OnEditorPreferencesChanged;
            preferences.Changed -= OnPreferencesChanged;
            preferences.Close();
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

        void OnEditorPreferencesChanged(object? sender, RuleEditorPreferencesEventArgs args) =>
            preferences.Update(args);

        void OnPreferencesChanged()
        {
            agent.SetPreferencesAvailable(preferences.Snapshot is not null);
            model.OnPreferencesChanged();
        }
    }
}

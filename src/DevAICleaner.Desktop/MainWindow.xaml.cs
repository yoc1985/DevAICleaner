using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() : this(new WindowsScanner(), DetectionCatalogStore.ForCurrentUser,
        testPresenter: null, includeRecycle: true, createApprovedRoots: ApprovedRootRegistry.ForCurrentUser,
        includeProjectFolderPermanent: true) { }

    internal static MainWindow CreateForPermanentCleanupFixture(ScanProtectionContext fixture,
        Func<DetectionCatalogStore> createStore, Func<CleanupReviewBinding, bool> testPresenter) =>
        new(WindowsScanner.CreateIsolatedPermanentScanner(fixture, TimeProvider.System), createStore,
            testPresenter, includeRecycle: false);

    internal static MainWindow CreateForRecycleCleanupFixture(ScanProtectionContext fixture,
        Func<DetectionCatalogStore> createStore, Func<CleanupReviewBinding, bool> testPresenter) =>
        new(WindowsScanner.CreateIsolatedPermanentScanner(fixture, TimeProvider.System), createStore,
            testPresenter, includeRecycle: true);

    private MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore,
        Func<CleanupReviewBinding, bool>? testPresenter, bool includeRecycle,
        Func<ApprovedRootRegistry>? createApprovedRoots = null, bool includeProjectFolderPermanent = false)
        : this(scanner, createStore, source => new InspectionView(source,
            recycle: includeRecycle ? new RecycleCleanupOperation(source) : null,
            permanentDelete: new PermanentCleanupOperation(source), testPresenter,
            projectFolders: includeProjectFolderPermanent ? new(source.InspectDotnetCleanupFoldersAsync,
                new InspectionProjectFolderCleanup(source), source.DeleteProjectFolderPermanentAsync) : null), createApprovedRoots) { }

    internal MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore)
        : this(scanner, createStore, source => new InspectionView(source)) { }

    private MainWindow(WindowsScanner scanner, Func<DetectionCatalogStore> createStore,
        Func<WindowsScanner, InspectionView> createInspection, Func<ApprovedRootRegistry>? createApprovedRoots = null)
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
        HarnessTemporaryFoldersWindow? temporaries = null;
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
        ApprovedRootsView? approved = null;
        if (createApprovedRoots is not null)
        {
            var approvedTab = new TabItem { Header = "_Carpetas aprobadas" };
            AutomationProperties.SetAutomationId(approvedTab, "ApprovedRootTab");
            approved = new(createApprovedRoots, model,
                () => ReferenceEquals(tabs.SelectedItem, approvedTab) && ReferenceEquals(inspection.DataContext, model),
                () => tabs.SelectedItem = manualTab);
            approvedTab.Content = approved;
            tabs.Items.Add(approvedTab);
            tabs.SelectionChanged += (_, args) =>
            {
                if (ReferenceEquals(args.Source, tabs) && args.RemovedItems.Contains(approvedTab))
                    approved.RetireView();
            };
        }
        var temporaryScan = new HarnessTemporaryFolderScan();
        var temporaryWorker = new SemaphoreSlim(1, 1);
        var temporaryTab = new TabItem { Header = "_Temporales de IA" };
        AutomationProperties.SetAutomationId(temporaryTab, "HarnessTemporaryFoldersTab");
        var temporaryButton = new Button
        {
            Content = "_Abrir inspección de temporales…", Padding = new(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 8, 0, 0)
        };
        AutomationProperties.SetAutomationId(temporaryButton, "OpenHarnessTemporaryFolders");
        temporaryButton.Click += (_, _) =>
        {
            if (temporaries is not null)
            {
                temporaries.Activate();
                return;
            }
            temporaries = new(InspectTemporaryFoldersAsync,
                () => ReferenceEquals(inspection.DataContext, model) ? model.SessionSettings : null,
                DateTimeOffset.UtcNow) { Owner = this };
            temporaries.Closed += (_, _) => temporaries = null;
            temporaries.Show();
        };
        var temporaryPanel = new StackPanel { Margin = new(12) };
        temporaryPanel.Children.Add(new TextBlock
        {
            Text = "Inspeccione subcarpetas de una ubicación elegida para temporales de IA, sin modificar archivos.",
            TextWrapping = TextWrapping.Wrap
        });
        temporaryPanel.Children.Add(temporaryButton);
        temporaryTab.Content = temporaryPanel;
        tabs.Items.Add(temporaryTab);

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
            approved?.Dispose();
            preferences.Close();
            agent.Dispose();
            inspection.Dispose();
        };

        void OnInspectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(InspectionViewModel.ProtectedPaths))
            {
                agent.InvalidateProtections();
                temporaries?.InvalidateProtections();
            }
        }

        void OnInspectionContextChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            temporaries?.InvalidateProtections();
            approved?.RetireView();
            model.RetireDetachedSavedRoot();
            agent.InvalidateProtections();
        }

        void OnEditorPreferencesChanged(object? sender, RuleEditorPreferencesEventArgs args) =>
            preferences.Update(args);

        void OnPreferencesChanged()
        {
            temporaries?.InvalidateProtections();
            agent.SetPreferencesAvailable(preferences.Snapshot is not null);
            model.OnPreferencesChanged();
        }

        async Task<HarnessTemporaryFolderResult> InspectTemporaryFoldersAsync(string root, DateTimeOffset cutoff,
            ScanSettings session, CancellationToken token)
        {
            var admitted = preferences.Snapshot;
            await temporaryWorker.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(async () =>
                {
                    var store = createStore();
                    if (store.Open(admitted).Snapshot is not { } current ||
                        admitted is not null && !admitted.IsSameRevision(current))
                        return Unavailable();
                    var restrictions = ScanSettings.Parse(JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        disabledRuleIds = Array.Empty<string>(),
                        protectedPaths = current.Catalog.ManualProtections.ProtectedPaths
                            .Union(session.ProtectedPaths, StringComparer.OrdinalIgnoreCase)
                    }));
                    var result = await temporaryScan.InspectAsync(root, cutoff, restrictions, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return current.IsSameRevision(store.Open(current).Snapshot) ? result : Unavailable();
                }, token).ConfigureAwait(false);
            }
            finally { temporaryWorker.Release(); }

            static HarnessTemporaryFolderResult Unavailable() =>
                new(ScanStatus.Refused, [], 0, SkipReason.ProtectionUnavailable);
        }
    }
}

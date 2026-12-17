using System.Collections.Immutable;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

// Dispatcher-owned. Only the progress mailbox can be called from a scanner thread.
internal sealed partial class InspectionViewModel : ObservableObject, IDisposable
{
    private readonly IInspectionScanner scanner;
    private readonly IInspectionPathActions paths;
    private readonly TimeProvider clock;
    private ImmutableArray<InspectionRow> rows = [];
    private readonly HashSet<InspectionRow> marks = [];
    private HashSet<InspectionRow> visible = [];
    private ImmutableArray<string> roots = [];
    private ScanSettings sessionSettings = ScanSettings.Default;
    private ScanRequest? completeRequest;
    private ManualScanPlan? completePlan;
    private InspectionPreferences? preferences;
    private long generation;
    private object? simulationRun;
    private object? folderRun;
    private bool disposed;
    private bool isScanning;
    private bool cancelRequested;
    private CleanMode mode;
    private ScanProgress progress;
    private string statusText = "Agregue una carpeta para empezar. No se realizará ninguna limpieza.";
    private string simulationText = "Marque elementos y pulse Simular para revalidar la selección.";
    private SimulationPreview? preview;
    private ImmutableArray<ScanOmission> omissions = [];
    private InspectionDiagnosis? diagnostics;
    private sealed record FolderDiagnosisOwner(long Generation, CatalogSnapshot? Preferences, SavedScope? Source,
        CancellationToken ScanToken);
    private FolderDiagnosisOwner? folderDiagnosisOwner;
    private sealed record NpmProjectFinding(FolderDiagnosisOwner Owner, ManualScanPlan Plan, ScanSettings Restrictions,
        long ViewRevision, bool Markable, InspectionDiagnosis Diagnosis);
    private NpmProjectFinding? npmProjectFinding;
    private CancellationTokenSource? activeNpmScan;
    private bool npmChecklistPending;
    private bool npmProjectViewAttached;
    private long npmProjectViewRevision;
    private ImmutableArray<InspectionRow> visibleRows = [];
    private string resultsStatusText = "";
    private InspectionRow? focusedRow;
    private long focusRevision;
    private string search = "";
    private string? category = "";
    private RiskLevel? riskFilter;
    private int minimumAgeDays;
    private bool? bytesAscending;

    internal InspectionViewModel(IInspectionScanner scanner, IInspectionPathActions paths, TimeProvider? clock = null,
        WindowsScanner? manualScanner = null, IManualCleanupOperation? recycle = null,
        IManualCleanupOperation? permanentDelete = null, Func<CleanupReviewBinding, bool>? presentCleanup = null,
        Func<string, string?>? pickManualFile = null, InspectionProjectFolderServices? projectFolderServices = null,
        Func<ProjectFolderConfirmation, bool>? presentProjectFolder = null)
    {
        this.scanner = scanner;
        this.paths = paths;
        this.clock = clock ?? TimeProvider.System;
        this.manualScanner = manualScanner;
        this.projectFolderServices = projectFolderServices;
        this.presentProjectFolder = presentProjectFolder;
        // A superseded caller can finish after the current operation has started. The VM's
        // generation/owner checks, not the command's last Task, govern publication.
        const AsyncRelayCommandOptions supersedable = AsyncRelayCommandOptions.AllowConcurrentExecutions;
        this.pickManualFile = pickManualFile;
        PickManualFileCommand = new(PickManualFileAsync, CanPickManualFile);
        ReviewManualProjectFileCommand = new(ReviewManualProjectFileAsync, CanReviewManualProjectFile);
        RemoveManualFileCommand = new(RemoveManualFile, CanEditManualFile);
        ClearManualFilesCommand = new(ClearManualFiles, () => !manualPickActive && !ManualFiles.Rows.IsEmpty);
        SimulateManualFilesCommand = new(SimulateManualFilesAsync, CanSimulateManualFiles, supersedable);
        CancelManualSimulationCommand = new(CancelManualSimulation, () => ActiveManualSimulation is not null);
        AnalyzeCommand = new(AnalyzeAsync, CanAnalyze, supersedable);
        PrepareScopeCommand = new(token => CanStartPreparing() ? PrepareScopeAsync(token) : Task.CompletedTask,
            CanStartPreparing, supersedable);
        ReviewFolderCommand = new(ReviewDiagnosticFolderAsync, CanReviewFolder);
        SimulateCommand = new(SimulateAsync, CanSimulate, supersedable);
        OpenFolderCommand = new(OpenFolderAsync, CanOpenFolder, supersedable);
        CancelScanCommand = new(CancelScan, CanCancelScan);
        SelectVisibleCommand = new(SelectVisible, CanSelectVisible);
        ToggleFocusedCommand = new(ToggleFocused, CanToggleFocused);
        ToggleResultMarkCommand = new(ToggleResultMark, CanToggleResultMark);
        ClearSelectionCommand = new(ClearSelection, () => marks.Count != 0);
        CopyFocusedCommand = new(CopyFocusedAsync, CanCopyFocused);
        CopyFocusedCommand.CanExecuteChanged += (_, _) => ReviewFolderCommand.NotifyCanExecuteChanged();
        ProtectFocusedCommand = new(ProtectFocused, () => FocusedRow is not null);
        this.presentCleanup = presentCleanup;
        if (manualScanner is not null && presentCleanup is not null && (recycle is not null || permanentDelete is not null))
        {
            cleanupDispatcher = Dispatcher.CurrentDispatcher;
            if (recycle is not null)
                RecycleCommand = new(() => RunCleanupAsync(CleanupAction.Recycle, recycle), CanReviewCleanup);
            if (permanentDelete is not null)
                PermanentDeleteCommand = new(() => RunCleanupAsync(CleanupAction.PermanentDelete, permanentDelete), CanReviewCleanup);
        }
        StopCleanupCommand = new(StopCleanup, () => CanStopCleanup);
        ReviewMarkedProjectFoldersCommand = new(ReviewMarkedProjectFolders, CanReviewMarkedProjectFolders);
        SimulateMarkedProjectFoldersCommand = new(SimulateMarkedProjectFoldersAsync, CanSimulateMarkedProjectFolders, supersedable);
        CancelProjectFolderSimulationCommand = new(InvalidateProjectFolderSimulation, () => IsProjectFolderSimulationRunning);
        ReviewProjectFolderPermanentCommand = new(ReviewProjectFolderPermanentAsync, CanReviewProjectFolderPermanent);
        ReviewProjectFolderRecycleCommand = new(ReviewProjectFolderRecycleAsync, CanReviewProjectFolderRecycle);
        StopProjectFolderCommand = new(RevokeProjectFolderAction, () => IsProjectFolderActionRunning);
        FocusProjectCommand = new(FocusProject, CanFocusProject);
        AnalyzeCommand.CanExecuteChanged += (_, _) => NotifyProjectFolderCommands();
        OpenFolderCommand.CanExecuteChanged += (_, _) =>
        {
            NotifyProjectFolderActionCommands();
            NotifyProjectFolderSimulationCommands();
        };
        AnalyzeCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        PrepareScopeCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        SimulateCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        SimulateCommand.CanExecuteChanged += (_, _) => SimulateManualFilesCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.CanExecuteChanged += (_, _) => SimulateManualFilesCommand.NotifyCanExecuteChanged();
        PickManualFileCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        CopyFocusedCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
        ReviewFolderCommand.CanExecuteChanged += (_, _) => FocusProjectCommand.NotifyCanExecuteChanged();
    }

    private bool CanStartPreparing() => ActiveProjectFolder is null && cleanupRun is null && CanPrepareScope();

    public AsyncRelayCommand AnalyzeCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public AsyncRelayCommand SimulateCommand { get; }
    public RelayCommand SelectVisibleCommand { get; }
    public RelayCommand ToggleFocusedCommand { get; }
    public RelayCommand<InspectionRow> ToggleResultMarkCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand CopyFocusedCommand { get; }
    public AsyncRelayCommand OpenFolderCommand { get; }
    public RelayCommand ProtectFocusedCommand { get; }
    public RelayCommand FocusProjectCommand { get; }

    public IReadOnlyList<InspectionOption<CleanMode>> ModeChoices { get; } =
        [new(CleanMode.AiDev, "IA y desarrollo"), new(CleanMode.General, "Limpieza general")];

    public IReadOnlyList<InspectionOption<string>> CategoryChoices =>
        [new("", "Todas"), .. new[] { "dotnet", "userTemp", "unknown" }.Concat(rows.Select(row => row.CategoryKey))
            .Distinct(StringComparer.Ordinal).Select(key => new InspectionOption<string>(key, InspectionText.Category(key)))];

    public IReadOnlyList<InspectionOption<RiskLevel?>> RiskChoices { get; } =
        [new(null, "Todos"), new(RiskLevel.Low, "Bajo"), new(RiskLevel.Medium, "Medio"),
            new(RiskLevel.High, "Alto"), new((RiskLevel)(-1), "Desconocido")];

    public IReadOnlyList<InspectionOption<int>> AgeChoices { get; } =
        [new(0, "Cualquiera"), new(1, "1 día o más"), new(7, "7 días o más"), new(30, "30 días o más"), new(90, "90 días o más")];

    public CleanMode Mode
    {
        get => mode;
        set
        {
            if (disposed || !Enum.IsDefined(value) || mode == value)
                return;
            var wasSaved = savedScope is not null;
            if (wasSaved)
                SetScopeSelection(ManualScopeKind.Folders, []);
            mode = value;
            if (!ResetScope("Modo cambiado. Revise las raíces y vuelva a analizar."))
                return;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeGuide));
            if (wasSaved)
                OnPropertyChanged(nameof(Roots));
        }
    }

    public string ModeGuide => (Mode, IsFolderScope) switch
    {
        (CleanMode.General, true) => @"Seleccione carpetas dentro de LocalAppData\Temp. Las reglas no amplían ese límite.",
        (CleanMode.General, false) => @"Solo se buscará en LocalAppData\Temp del usuario actual; los resultados son de solo inspección.",
        (_, true) => "Seleccione carpetas de proyectos. No se amplía la búsqueda a repositorios anidados ni al interior de obj.",
        _ => "Solo inspección en unidades locales fijas compatibles. Se excluyen otros perfiles, repositorios anidados y el interior de obj."
    };

    public ImmutableArray<string> Roots => roots;
    public ImmutableArray<string> ProtectedPaths => sessionSettings.ProtectedPaths;
    internal ScanSettings SessionSettings => sessionSettings;
    private bool PreferencesReady => preferences is null || preferences.Snapshot is not null;
    private bool HasCompleteFolderObservation => completePlan is not null || completeRequest is not null;
    private Task<bool> CheckPreferencesAsync(CancellationToken token) =>
        preferences?.CheckAsync(token) ?? Task.FromResult(!token.IsCancellationRequested);

    internal void BindPreferences(InspectionPreferences source)
    {
        preferences = source;
        OnPreferencesChanged();
    }

    internal void OnPreferencesChanged()
    {
        if (!PreferencesReady && savedScope is { } source)
        {
            RetireSavedScope(source);
            return;
        }
        ResetScope(PreferencesReady ? "Preferencias verificadas. Revise el alcance y vuelva a analizar."
            : "Resultados descartados. Cargue las preferencias en Rutas y reglas de búsqueda antes de continuar.");
    }

    public string Search
    {
        get => search;
        set { if (SetProperty(ref search, value ?? "")) RefreshFilters(); }
    }

    public string? Category
    {
        get => category;
        set { if (SetProperty(ref category, value)) RefreshFilters(); }
    }

    public RiskLevel? RiskFilter
    {
        get => riskFilter;
        set
        {
            if (!SetProperty(ref riskFilter, value))
                return;
            RefreshFilters();
            OnPropertyChanged(nameof(RiskChoice));
        }
    }

    public InspectionOption<RiskLevel?> RiskChoice
    {
        get => RiskChoices.First(option => option.Value == (riskFilter is { } level && !Enum.IsDefined(level)
            ? (RiskLevel)(-1) : riskFilter));
        set { if (value is not null) RiskFilter = value.Value; }
    }

    public int MinimumAgeDays
    {
        get => minimumAgeDays;
        set { if (value is >= 0 and <= 3650 && SetProperty(ref minimumAgeDays, value)) RefreshFilters(); }
    }

    public ImmutableArray<InspectionRow> VisibleRows
    {
        get => visibleRows;
        private set => SetScopeProperty(ref visibleRows, value);
    }

    public InspectionRow? FocusedRow
    {
        get => focusedRow;
        set
        {
            var next = !disposed && value is not null && visible.Contains(value) ? value : null;
            if (!SetProperty(ref focusedRow, next))
                return;
            ++focusRevision;
            InvalidateFolder();
            NotifyRowActions();
        }
    }

    public string FocusedMarkText => FocusedRow?.IsMarked == true ? "Quitar marca del elemento" : "Marcar elemento activo";
    public int SelectionCount => marks.Count;
    public int HiddenSelectionCount => marks.Count(row => !visible.Contains(row));
    public ImmutableArray<InspectionRow> ActionRows => [.. rows.Where(marks.Contains)];
    public string ResultsStatusText => resultsStatusText;
    public string MarkSummaryText => $"Marcados: {SelectionCount:N0} ({HiddenSelectionCount:N0} fuera del filtro)";
    public string SelectionText => $"Visibles: {VisibleRows.Length:N0} de {rows.Length:N0} · {MarkSummaryText}";
    public bool IsScanning
    {
        get => isScanning;
        private set => SetScopeProperty(ref isScanning, value);
    }

    public ScanProgress Progress
    {
        get => progress;
        private set
        {
            if (SetScopeProperty(ref progress, value))
                OnPropertyChanged(nameof(ProgressText));
        }
    }

    public string ProgressText => (volumeProgress is null ? "" : volumeProgress + " · ")
        + $"Entradas: {Progress.EntriesVisited:N0} · "
        + $"Resultados: {Progress.CandidatesFound:N0} · Tiempo: {Progress.Elapsed:hh\\:mm\\:ss}";
    public string StatusText
    {
        get => statusText;
        private set => SetScopeProperty(ref statusText, value);
    }

    public ImmutableArray<ScanOmission> Omissions
    {
        get => omissions;
        private set
        {
            if (SetScopeProperty(ref omissions, value))
                OnPropertyChanged(nameof(OmissionsText));
        }
    }

    public string OmissionsText => Omissions.IsEmpty ? "Omisiones: ninguna registrada"
        : $"Omisiones: {Omissions.Sum(omission => (long)omission.Count):N0} ({Omissions.Length:N0} motivos)";

    public InspectionDiagnosis? Diagnostics => npmProjectFinding is { } finding && CanOwnNpmProject(finding)
        ? finding.Diagnosis
        : folderDiagnosisOwner is not { } owner || CanOwnFolderDiagnosis(owner) ? diagnostics : null;
    public bool HasDiagnostics => Diagnostics is not null;
    public string? NpmProjectPath => npmProjectFinding is { } finding && CanOwnNpmProject(finding)
        ? finding.Diagnosis.NpmPaths.FirstOrDefault() : null;

    private bool CanOwnFolderDiagnosis(FolderDiagnosisOwner owner) =>
        !disposed && Mode == CleanMode.AiDev && IsFolderScope && owner.Generation == generation &&
        PreferencesReady && ReferenceEquals(preferences?.Snapshot, owner.Preferences) &&
        ReferenceEquals(savedScope, owner.Source) &&
        (!owner.ScanToken.CanBeCanceled || !cancelRequested && !owner.ScanToken.IsCancellationRequested);

    internal void SetNpmProjectViewAttached(bool attached)
    {
        if (disposed || npmProjectViewAttached == attached)
            return;
        npmProjectViewAttached = attached;
        ++npmProjectViewRevision;
        if (!attached)
            activeNpmScan?.Cancel();
        ClearNpmProject();
    }

    private bool CanOwnNpmProject(NpmProjectFinding finding) =>
        npmProjectViewAttached && finding.ViewRevision == npmProjectViewRevision && finding.Owner.Source is null &&
        (!finding.Markable || ReferenceEquals(completePlan, finding.Plan)) &&
        ReferenceEquals(sessionSettings, finding.Restrictions) && CanOwnFolderDiagnosis(finding.Owner);

    private async Task PublishNpmScopeAsync(ManualScanPlan plan, NpmScopeObservation report,
        FolderDiagnosisOwner owner, ScanSettings restrictions, long viewRevision)
    {
        if (diagnostics is not { } primary || (report.Folders.IsEmpty && report.Omissions.IsEmpty))
            return;
        var diagnosis = primary with
        {
            NpmPaths = [.. report.Folders.Select(folder => folder.FullPath)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal)],
            NpmOmissions = [.. report.Omissions.OrderBy(entry => entry.Key)
                .Select(entry => new ScanOmission(entry.Key, entry.Value))]
        };
        var result = new NpmProjectFinding(owner, plan, restrictions, viewRevision,
            primary.Status == ScanStatus.Complete, diagnosis);
        if (ActiveProjectFolder is not null || !CanOwnNpmProject(result))
            return;

        using var run = CancellationTokenSource.CreateLinkedTokenSource(owner.ScanToken);
        result = result with { Owner = owner with { ScanToken = run.Token } };
        activeNpmScan = run;
        try
        {
            // The scanner already settled in the shared read slot. Give the dispatcher a
            // chance to retire this presentation without discarding the primary report.
            IsScanning = true;
            NotifyNpmScanCommands();
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (ReferenceEquals(activeNpmScan, run) && CanOwnNpmProject(result) && await CheckPreferencesAsync(run.Token))
                PublishNpmProject(result);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(activeNpmScan, run))
            {
                activeNpmScan = null;
                IsScanning = false;
                NotifyNpmScanCommands();
            }
        }
    }

    private void NotifyNpmScanCommands()
    {
        CancelScanCommand.NotifyCanExecuteChanged();
        AnalyzeCommand.NotifyCanExecuteChanged();
        PrepareScopeCommand.NotifyCanExecuteChanged();
    }

    private void PublishNpmProject(NpmProjectFinding finding)
    {
        if (!CanOwnNpmProject(finding))
            return;
        npmProjectFinding = finding;
        SetNpmProjectFolders(finding.Markable ? finding.Diagnosis.NpmPaths : []);
        if (!ReferenceEquals(npmProjectFinding, finding))
            return;
        OnPropertyChanged(nameof(NpmProjectPath));
        if (!ReferenceEquals(npmProjectFinding, finding))
            return;
        NotifyDiagnostics(finding.Owner.Generation);
        if (!ReferenceEquals(npmProjectFinding, finding))
            return;
        if (CanOwnNpmProject(finding))
            npmProjectFinding = finding with { Owner = finding.Owner with { ScanToken = default } };
        else
            ClearNpmProject();
    }

    private void ClearNpmProject()
    {
        if (npmProjectFinding is null)
            return;
        var current = generation;
        npmProjectFinding = null;
        SetNpmProjectFolders([]);
        if (current != generation || npmProjectFinding is not null)
            return;
        OnPropertyChanged(nameof(NpmProjectPath));
        if (current == generation && npmProjectFinding is null)
            NotifyDiagnostics(current);
    }

    public SimulationPreview? Preview
    {
        get => preview;
        private set
        {
            if (SetProperty(ref preview, value))
                OnPropertyChanged(nameof(SimulationText));
        }
    }

    public string SimulationText => Preview?.Summary ?? simulationText;

    internal bool AddRoots(IEnumerable<string> selected)
    {
        if (disposed || !IsFolderScope)
            return false;
        try
        {
            var next = roots.ToBuilder();
            var picked = new List<string>();
            foreach (var path in selected.Take(129))
            {
                var canonical = ValidatePath(path, allowVolume: false);
                if (!next.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                {
                    next.Add(canonical);
                    picked.Add(canonical);
                }
            }
            if (next.Count > 128)
                throw new JsonException();
            if (next.Count == roots.Length)
                return false;
            roots = next.ToImmutable();
            foreach (var path in picked)
                explicitlyPickedRoots.Add(path);
        }
        catch (JsonException)
        {
            StatusText = "Raíces sin cambios. Elija hasta 128 carpetas locales, no unidades completas.";
            return false;
        }
        savedScope = null;
        ResetScope("Raíces actualizadas. Vuelva a analizar.");
        OnPropertyChanged(nameof(Roots));
        return true;
    }

    internal void RemoveRoot(string path)
    {
        if (disposed || !IsFolderScope || !roots.Contains(path))
            return;
        roots = roots.Remove(path);
        explicitlyPickedRoots.Remove(path);
        savedScope = null;
        ResetScope("Raíz retirada. Vuelva a analizar con las carpetas restantes.");
        OnPropertyChanged(nameof(Roots));
    }

    internal bool ProtectPath(string path)
    {
        if (disposed)
            return false;
        string canonical;
        try
        {
            canonical = ValidatePath(path, allowVolume: true);
            if (ProtectedPaths.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            {
                StatusText = "La ruta ya está protegida para esta sesión.";
                return false;
            }
            sessionSettings = Restrict(ProtectedPaths.Add(canonical));
        }
        catch (JsonException)
        {
            StatusText = "No se agregó la protección. La ruta o la lista de protecciones no es válida.";
            return false;
        }
        // Both paths use validated DOS syntax. This is a known refusal, not an admission:
        // a protected descendant does not disqualify the root, and review still checks policy.
        if (savedScope is { } source &&
            (source.Selection.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
             source.Selection.Path.StartsWith(canonical[^1] == '\\' ? canonical : canonical + "\\", StringComparison.OrdinalIgnoreCase)))
            RetireSavedScope(source);
        else
            ResetScope("Ruta protegida para esta sesión. Resultados descartados; vuelva a analizar.");
        OnPropertyChanged(nameof(ProtectedPaths));
        return true;
    }

    internal void ReportPickerFailure() => StatusText = "No se pudo abrir el selector de carpetas. No se aplicaron cambios.";

    private static ScanSettings Restrict(IEnumerable<string> paths) =>
        ScanSettings.Parse(JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = paths }));

    private static string ValidatePath(string path, bool allowVolume)
    {
        var canonical = Restrict([path]).ProtectedPaths.Single();
        if (!allowVolume && canonical.Length == 3)
            throw new JsonException();
        return canonical;
    }

    internal void SortBytes(bool ascending)
    {
        bytesAscending = ascending;
        RefreshFilters();
    }

    private void RefreshFilters()
    {
        var current = generation;
        var now = clock.GetUtcNow();
        var age = TimeSpan.FromDays(MinimumAgeDays);
        var term = Search.Trim();
        var filtered = rows.Where(row => (term.Length == 0
                || row.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.RuleId.Contains(term, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(Category) || row.CategoryKey == Category)
            && (RiskFilter is not { } risk || (Enum.IsDefined(risk) ? row.Risk == risk : !Enum.IsDefined(row.Risk)))
            && (MinimumAgeDays == 0 || now - row.LastWriteTimeUtc >= age));
        var view = (bytesAscending switch
        {
            true => filtered.OrderBy(row => row.EstimatedBytes),
            false => filtered.OrderByDescending(row => row.EstimatedBytes),
            null => filtered
        }).ToImmutableArray();
        visible = view.ToHashSet();
        if (FocusedRow is { } focused && !visible.Contains(focused))
            FocusedRow = null;
        if (current != generation)
            return;
        VisibleRows = view;
        if (current == generation)
            NotifySelection();
        if (current == generation)
            UpdateResultsStatus();
    }

    private void UpdateResultsStatus()
    {
        var status = InspectionText.ResultsStatus(VisibleRows.Length, rows.Length);
        if (status == resultsStatusText)
            return;
        resultsStatusText = status;
        OnPropertyChanged(nameof(ResultsStatusText));
    }

    private bool CanAnalyze() => !disposed && PreferencesReady && !IsScanning && cleanupRun is null && ActiveProjectFolder is null &&
        (manualScanner is null ? !Roots.IsEmpty : prepared?.Plan is not null);

    private async Task AnalyzeAsync(CancellationToken token)
    {
        if (!CanAnalyze())
            return;
        var preparation = prepared;
        var plan = preparation?.Plan;
        var scope = ScopeKind;
        var scanMode = Mode;
        var restrictions = sessionSettings;
        var folderScope = scope == ManualScopeKind.Folders;
        var request = plan is null && folderScope ? new ScanRequest(scanMode, Roots, restrictions) : null;
        var current = ++generation;
        var viewRevision = manualFileViewRevision;
        var npmViewRevision = npmProjectViewRevision;
        IsScanning = true;
        if (current != generation)
            return;
        cancelRequested = false;
        ClearSnapshot();
        if (current != generation)
            return;
        StatusText = "Analizando el alcance seleccionado…";
        AnalyzeCommand.NotifyCanExecuteChanged();
        PrepareScopeCommand.NotifyCanExecuteChanged();
        CancelScanCommand.NotifyCanExecuteChanged();
        if (current != generation)
            return;

        var mailbox = new ProgressMailbox();
        using var stopProgress = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pump = PumpProgressAsync(current, mailbox, stopProgress.Token);
        ManualFileObservation? offer = null;
        FolderDiagnosisOwner? projectFolder = null;
        NpmScopeObservation? npmReport = null;
        ImmutableArray<DotnetCleanupFolderEvidence> exactFindings = [];
        ImmutableArray<ProjectFolderObservation> observedFolders = [];
        CancellationTokenSource? savedGeneration = null;
        try
        {
            var ready = await CheckPreferencesAsync(token);
            if (current != generation)
                return;
            token.ThrowIfCancellationRequested();
            if (!ready || !await CheckSavedScopeAsync(current, token) || current != generation)
                return;
            var source = savedScope;
            if (source is not null && manualScanner?.IsApprovedRootPlan(plan, source.Selection) != true)
            {
                RetireSavedScope(source);
                return;
            }
            if (folderScope && scanMode == CleanMode.AiDev)
                projectFolder = new(current, preferences?.Snapshot, source, token);
            InspectionResult result;
            ScanResult? savedResult = null;
            ManualProjectScanResult? projectReport = null;
            if (plan is not null && manualScanner is not null)
            {
                ScanResult scan;
                if (source is not null)
                {
                    savedGeneration = CancellationTokenSource.CreateLinkedTokenSource(token);
                    projectReport = await manualScanner.ScanManualProjectFoldersAsync(plan, savedGeneration.Token, mailbox,
                        source.Registry, source.Selection);
                    savedResult = scan = projectReport.Scan;
                }
                else if (projectFolder is not null)
                {
                    projectReport = await manualScanner.ScanManualProjectFoldersAsync(plan, token, mailbox,
                        inspectNpm: npmProjectViewAttached && npmViewRevision == npmProjectViewRevision);
                    scan = projectReport.Scan;
                }
                else
                    scan = await manualScanner.ScanManualAsync(plan, token, mailbox);
                result = new(scan.Status, scan.Items.Select(InspectionScanner.Project).ToImmutableArray(), scan.Omissions, scan.Progress);
            }
            else
                result = await scanner.ScanAsync(request!, token, mailbox);
            if (current != generation || (preferences is not null &&
                (!await CheckPreferencesAsync(CancellationToken.None) || current != generation)))
                return;
            if (!await CheckSavedScopeAsync(current, CancellationToken.None) || current != generation)
                return;
            var stopped = token.IsCancellationRequested || result.Status == ScanStatus.Cancelled;
            var complete = !stopped && result.Status == ScanStatus.Complete;
            completeRequest = complete ? request : null;
            completePlan = complete && folderScope ? plan : null;
            if (complete && source is null && projectReport is not null)
                observedFolders = projectReport.ProjectFolders;
            rows = result.Items.Select(item => new InspectionRow(item, complete, inspectionOnlyScope: !folderScope)).ToImmutableArray();
            OnPropertyChanged(nameof(CategoryChoices));
            if (current != generation)
                return;
            var reported = result.Omissions;
            if (stopped && !reported.ContainsKey(SkipReason.Cancelled))
                reported = reported.Add(SkipReason.Cancelled, 1);
            var scanOmissions = reported.OrderBy(report => report.Key).Select(report => new ScanOmission(report.Key, report.Value)).ToImmutableArray();
            Omissions = scanOmissions;
            if (current != generation)
                return;
            Progress = result.Progress;
            if (current != generation)
                return;
            RefreshFilters();
            if (current != generation)
                return;
            StatusText = stopped ? "Análisis cancelado. Los resultados disponibles son solo para inspección."
                : result.Status switch
                {
                    ScanStatus.Complete when folderScope => "Análisis completo. Puede inspeccionar los resultados o simular una selección elegible.",
                    ScanStatus.Complete => "Análisis completo. Los resultados del alcance por unidad son solo para inspección.",
                    ScanStatus.Partial => "Análisis parcial. Revise las omisiones. Los resultados son solo para inspección.",
                    _ when reported.ContainsKey(SkipReason.ScanBusy) => InspectionText.For(SkipReason.ScanBusy) + ".",
                    _ => "Análisis rechazado. Revise las omisiones y el alcance seleccionado."
                };
            if (complete && preparation?.Status == ScanStatus.Complete && savedResult is not null && source is not null)
                offer = new(source, savedResult, restrictions, current, viewRevision, savedGeneration!);
            if (current == generation && !stopped && !cancelRequested && !token.IsCancellationRequested &&
                 (!folderScope || (projectFolder is not null && (!result.Items.IsEmpty ||
                     projectReport is { ProjectFolders.IsEmpty: false } or { BuildOmissions.IsEmpty: false }
                        or { Npm.Folders.IsEmpty: false } or { Npm.Omissions.IsEmpty: false }))) &&
                preparation is not null && result.Status is ScanStatus.Complete or ScanStatus.Partial)
            {
                var next = InspectionDiagnosis.FromObservations(scanMode, scope, result.Status,
                    preparation.Roots, scanOmissions, result.Items,
                    projectReport is null ? [] : [.. projectReport.ProjectFolders.Select(folder =>
                        new InspectionProjectFolder(folder.FullPath, folder is DotnetBuildFolderObservation))],
                    projectReport is null ? [] : [.. projectReport.BuildOmissions.OrderBy(entry => entry.Key)
                        .Select(entry => new ScanOmission(entry.Key, entry.Value))]);
                OnPropertyChanging(nameof(Diagnostics));
                // A notification can cancel this scan or start a new generation. No callbacks
                // between checking ownership and replacing the diagnosis.
                if (current == generation && !cancelRequested && !token.IsCancellationRequested &&
                    (projectFolder is null || CanOwnFolderDiagnosis(projectFolder)))
                {
                    diagnostics = next;
                    folderDiagnosisOwner = projectFolder;
                    if (!folderScope)
                        SetFolderReviewOffer(next, current, token);
                    NotifyDiagnostics(current);
                }
            }

            // The complete legacy result is already published; a stopped or failed
            // supplemental pass cannot turn it into a partial file report.
            if (complete && CanFindProjectFolders() && projectFolder is { } folderOwner &&
                CanOwnFolderDiagnosis(folderOwner) && projectFolderServices is not null &&
                preparation is { Status: ScanStatus.Complete, Roots: [{ Omission: null, SearchPath: { } project }] } &&
                ReferenceEquals(completePlan, plan) && plan is not null)
            {
                if (ReferenceEquals(folderDiagnosisOwner, folderOwner))
                    folderDiagnosisOwner = folderOwner with { ScanToken = default };
                exactFindings = await FindProjectFoldersAsync(plan, project, token);
                if (current == generation && token.IsCancellationRequested)
                    StatusText = "Análisis completo. Se canceló la búsqueda adicional de carpetas completas.";
                if (!exactFindings.IsEmpty && CanFindProjectFolders() && !await CheckPreferencesAsync(token))
                    exactFindings = [];
            }
            if (!stopped && current == generation)
            {
                npmReport = projectReport?.Npm;
                // While there are verified npm rows waiting to join the checklist, the
                // already-published .NET rows must not offer an incomplete mixed review.
                npmChecklistPending = complete && npmReport is { Folders.IsEmpty: false };
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (current == generation)
            {
                Omissions = [new(SkipReason.Cancelled, 1)];
                StatusText = "Análisis cancelado.";
            }
        }
        catch (Exception)
        {
            if (current == generation)
            {
                ClearSnapshot();
                if (current == generation)
                    StatusText = "No se pudo terminar el análisis. Revise el alcance e inténtelo de nuevo.";
            }
        }
        finally
        {
            try
            {
                stopProgress.Cancel();
                if (current == generation)
                {
                    IsScanning = false;
                    CancelScanCommand.NotifyCanExecuteChanged();
                    AnalyzeCommand.NotifyCanExecuteChanged();
                    PrepareScopeCommand.NotifyCanExecuteChanged();
                    volumeProgress = null;
                    OnPropertyChanged(nameof(ProgressText));
                    NotifySelection();
                }
                await pump;
                if ((!exactFindings.IsEmpty || !observedFolders.IsEmpty) && ReferenceEquals(completePlan, plan) &&
                    projectFolder is { } owner && CanOwnFolderDiagnosis(owner))
                {
                    publishingProjectFolders = token;
                    try
                    {
                        SetProjectFolders(exactFindings, observedFolders);
                        if (current == generation && !CanOwnFolderDiagnosis(owner))
                        {
                            RevokeProjectFolderAction();
                            SetProjectFolders([]);
                        }
                    }
                    finally
                    {
                        if (current == generation)
                            publishingProjectFolders = default;
                    }
                }
                if (current == generation && folderReviewOffer is not null)
                {
                    settledDiagnosisGeneration = current;
                    ReviewFolderCommand.NotifyCanExecuteChanged();
                }
                if (offer is not null && CanOwnManualFiles(offer))
                {
                    manualFileObservation = offer;
                    savedGeneration = null; // The view now owns this exact observation and token.
                    SetManualFiles(new(true, [], "Elija un archivo directo de la carpeta aprobada."));
                }
            }
            finally
            {
                RetireManualFileGeneration(savedGeneration);
                // A synchronous binding or command observer can cancel while the
                // offer is being published. Refresh the binding only for that offer;
                // the callback may already have installed a newer generation.
                if (offer?.Token.IsCancellationRequested == true && ReferenceEquals(manualFileObservation, offer))
                    InvalidateManualFiles();
                if (current == generation && projectFolder is not null && ReferenceEquals(folderDiagnosisOwner, projectFolder))
                {
                    // A callback may cancel during publication. Notify the view of
                    // retirement, but leave a replacement generation untouched. Once
                    // settled, the summary follows the result, not the command lifetime.
                    if (!CanOwnFolderDiagnosis(projectFolder))
                        ClearDiagnostics(current);
                    else
                        folderDiagnosisOwner = projectFolder with { ScanToken = default };
                }
            }
        }

        try
        {
            if (npmReport is not null && plan is not null && projectFolder is { } npmOwner)
                await PublishNpmScopeAsync(plan, npmReport, npmOwner, restrictions, npmViewRevision);
        }
        finally
        {
            if (current == generation && npmChecklistPending)
            {
                npmChecklistPending = false;
                NotifyProjectFolderCommands();
            }
        }

        bool CanFindProjectFolders() => current == generation && !cancelRequested && !token.IsCancellationRequested &&
            Roots.Length == 1 && savedScope is null && preferences?.Snapshot is not null;
    }

    private bool CanCancelScan() => activeNpmScan is { } optional
        ? !optional.IsCancellationRequested
        : IsScanning && !cancelRequested;

    private void CancelScan()
    {
        if (activeNpmScan is { } optional)
        {
            optional.Cancel();
            CancelScanCommand.NotifyCanExecuteChanged();
            return;
        }
        if (!IsScanning || cancelRequested)
            return;
        cancelRequested = true;
        StatusText = "Cancelando la espera del análisis…";
        CancelScanCommand.NotifyCanExecuteChanged();
        AnalyzeCommand.Cancel();
    }

    private async Task PumpProgressAsync(long current, ProgressMailbox mailbox, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (current != generation || !IsScanning || cancelRequested)
                    return;
                if (mailbox.Take() is { } latest)
                {
                    if (IsFolderScope)
                        Progress = latest.Totals;
                    else
                        SetVolumeProgress(latest);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // At most one value awaiting the dispatcher; no dispatcher post per reported value.
    private sealed class ProgressMailbox : IProgress<ScanProgress>, IProgress<ManualScanProgress>
    {
        private readonly object gate = new();
        private ManualScanProgress? latest;

        public void Report(ScanProgress value) => Report(new ManualScanProgress(value, null, 0, 0));

        public void Report(ManualScanProgress value)
        {
            lock (gate) latest = value;
        }

        internal ManualScanProgress? Take()
        {
            lock (gate)
            {
                var value = latest;
                latest = null;
                return value;
            }
        }
    }

    private bool CanSelectVisible() => HasCompleteFolderObservation && !IsScanning
        && VisibleRows.Any(row => row.CanMarkInBulk && !row.IsMarked);

    private void SelectVisible()
    {
        if (!CanSelectVisible())
            return;
        InvalidateCleanup();
        InvalidateSimulation();
        foreach (var row in VisibleRows)
            if (row.CanMarkInBulk && marks.Add(row))
                row.IsMarked = true;
        NotifySelection();
    }

    private bool CanToggleMark(InspectionRow? row) => !disposed && !IsScanning && HasCompleteFolderObservation &&
        row is { CanMark: true } && visible.Contains(row);

    private bool CanToggleFocused() => CanToggleMark(FocusedRow);

    private bool CanToggleResultMark(InspectionRow? row) =>
        Mode == CleanMode.General && IsFolderScope && CanToggleMark(row);

    private void ToggleFocused() => ToggleMark(FocusedRow);

    private void ToggleResultMark(InspectionRow? row)
    {
        if (CanToggleResultMark(row))
            ToggleMark(row);
    }

    private void ToggleMark(InspectionRow? row)
    {
        if (row is null || !CanToggleMark(row))
            return;
        var current = generation;
        InvalidateCleanup();
        // Invalidation notifies observers. Do not mark a row retired during those callbacks.
        if (current != generation || !CanToggleMark(row))
            return;
        InvalidateSimulation();
        if (current != generation || !CanToggleMark(row))
            return;
        if (!marks.Remove(row))
            marks.Add(row);
        row.IsMarked = marks.Contains(row);
        NotifySelection();
    }

    private void ClearSelection()
    {
        if (marks.Count == 0)
            return;
        InvalidateCleanup();
        InvalidateSimulation();
        ClearMarks();
        NotifySelection();
    }

    private void ClearMarks()
    {
        foreach (var row in marks)
            row.IsMarked = false;
        marks.Clear();
    }

    private bool CanSimulate() => !disposed && PreferencesReady && !IsScanning && HasCompleteFolderObservation
        && marks.Count != 0 && simulationRun is null && folderRun is null && cleanupRun is null;

    private async Task SimulateAsync(CancellationToken token)
    {
        if (!CanSimulate())
            return;
        var request = completeRequest;
        var selected = rows.Where(marks.Contains).Select(row => row.Observation).ToImmutableArray();
        var plan = completePlan;
        var hiddenAtStart = HiddenSelectionCount;
        var current = generation;
        var owner = simulationRun = new object();
        Preview = null;
        ShowSimulationText($"Revalidando {selected.Length:N0} elementos sin modificar archivos…");
        NotifySimulationSlotChanged();

        // U2 may read the entire request for each item. Limit the whole simulation as well,
        // and stop at systemic failures rather than queueing work behind a draining read.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter((request?.Limits ?? ScanLimits.Default).MaxElapsed);
        var entries = ImmutableArray.CreateBuilder<SimulationEntry>(selected.Length);
        SkipReason? stop = null;
        try
        {
            if (!await CheckPreferencesAsync(token) || !OwnsSimulation())
                return;
            foreach (var observation in selected)
            {
                if (!OwnsSimulation() || token.IsCancellationRequested)
                    return;
                if (budget.IsCancellationRequested)
                    stop ??= SkipReason.ElapsedLimit;
                if (stop is { } early)
                {
                    Add(early, wasChecked: false);
                    continue;
                }
                try
                {
                    var check = await RevalidateAsync(request, plan, observation, budget.Token).WaitAsync(budget.Token);
                    if (!OwnsSimulation() || token.IsCancellationRequested)
                        return;
                    if (budget.IsCancellationRequested)
                    {
                        stop = SkipReason.ElapsedLimit;
                        Add(stop, wasChecked: false);
                        continue;
                    }
                    var exclusion = ExclusionFor(check);
                    Add(exclusion, wasChecked: true);
                    if (exclusion is SkipReason.ScanBusy or SkipReason.IncompleteScan or SkipReason.Cancelled
                        or SkipReason.ElapsedLimit or SkipReason.SettingsUnavailable or SkipReason.ProtectionUnavailable
                        or SkipReason.CatalogUnavailable)
                        stop = exclusion;
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested)
                {
                    if (!OwnsSimulation() || token.IsCancellationRequested)
                        return;
                    stop = SkipReason.ElapsedLimit;
                    Add(stop, wasChecked: false);
                }
                catch (Exception)
                {
                    if (!OwnsSimulation() || token.IsCancellationRequested)
                        return;
                    stop = SkipReason.ObjectUnavailable;
                    Add(stop, wasChecked: false);
                }

                void Add(SkipReason? reason, bool wasChecked) => entries.Add(new(
                    Path.GetFileName(observation.FullPath), observation.FullPath, observation.EstimatedBytes,
                    observation.RecyclingAvailable, reason, wasChecked));
            }
            if (OwnsSimulation() && !token.IsCancellationRequested && await CheckPreferencesAsync(token) && OwnsSimulation())
                Preview = new(current, hiddenAtStart, stop is null, entries.MoveToImmutable());
        }
        finally
        {
            if (OwnsSimulation())
            {
                simulationRun = null;
                NotifySimulationSlotChanged();
            }
        }

        bool OwnsSimulation() => ReferenceEquals(simulationRun, owner) && current == generation;
    }

    private static SkipReason? ExclusionFor(ScanRevalidation check) =>
        check.IsCurrent && check.Reason is null ? null : check.Reason ?? SkipReason.SnapshotChanged;

    private Task<ScanRevalidation> RevalidateAsync(ScanRequest? request, ManualScanPlan? plan,
        InspectionObservation observation, CancellationToken token) => (plan, request) switch
        {
            (not null, _) when manualScanner is not null && observation.Original is { } original =>
                manualScanner.RevalidateManualAsync(plan, original, token),
            (null, not null) => scanner.RevalidateAsync(request, observation, token),
            _ => Task.FromResult(new ScanRevalidation(false, SkipReason.SnapshotChanged))
        };

    private bool CanOpenFolder() => !disposed && PreferencesReady && !IsScanning && HasCompleteFolderObservation
        && folderRun is null && simulationRun is null && cleanupRun is null && FocusedRow?.Observation.IsTechnicalCandidate == true;

    private async Task OpenFolderAsync(CancellationToken token)
    {
        if (!CanOpenFolder() || FocusedRow is not { } row)
            return;
        var request = completeRequest;
        var current = generation;
        var plan = completePlan;
        var owner = folderRun = new object();
        OpenFolderCommand.NotifyCanExecuteChanged();
        SimulateCommand.NotifyCanExecuteChanged();
        NotifyCleanupCommands();
        StatusText = "Verificando el elemento antes de abrir su carpeta…";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!await CheckPreferencesAsync(budget.Token) || !OwnsOpen())
                return;
            var canonical = ValidatePath(row.FullPath, allowVolume: false);
            if (!string.Equals(canonical, row.FullPath, StringComparison.OrdinalIgnoreCase)
                || Path.GetDirectoryName(canonical) is not { Length: > 3 and < 260 } folder || folder.Contains(','))
            {
                StatusText = "La ruta no es compatible con la apertura de carpetas.";
                return;
            }
            var check = await RevalidateAsync(request, plan, row.Observation, budget.Token).WaitAsync(budget.Token);
            if (!OwnsOpen() || token.IsCancellationRequested)
                return;
            var exclusion = budget.IsCancellationRequested ? SkipReason.ElapsedLimit : ExclusionFor(check);
            if (exclusion is { } reason)
            {
                StatusText = $"No se abrió la carpeta. {InspectionText.For(reason)}.";
                return;
            }
            if (!await CheckPreferencesAsync(budget.Token) || !OwnsOpen())
                return;
            paths.OpenFolder(folder);
            StatusText = "Carpeta solicitada al Explorador.";
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            if (OwnsOpen() && !token.IsCancellationRequested)
                StatusText = "No se abrió la carpeta: se agotó el tiempo de verificación.";
        }
        catch (Exception)
        {
            if (OwnsOpen())
                StatusText = "No se pudo verificar o abrir la carpeta.";
        }
        finally
        {
            if (OwnsOpen())
            {
                folderRun = null;
                OpenFolderCommand.NotifyCanExecuteChanged();
                SimulateCommand.NotifyCanExecuteChanged();
                NotifyCleanupCommands();
            }
        }

        bool OwnsOpen() => ReferenceEquals(folderRun, owner) && current == generation &&
            ReferenceEquals(row, FocusedRow);
    }

    private bool CanCopyFocused() => !disposed && PreferencesReady && FocusedRow is not null;

    private async Task CopyFocusedAsync()
    {
        if (!CanCopyFocused() || FocusedRow is not { } row)
            return;
        var current = generation;
        var focus = focusRevision;
        if (!await CheckPreferencesAsync(CancellationToken.None) || !CanCopyFocused() ||
            current != generation || focus != focusRevision || !ReferenceEquals(row, FocusedRow))
            return;
        try
        {
            paths.Copy(row.FullPath);
            StatusText = "Ruta copiada.";
        }
        catch (Exception)
        {
            StatusText = "No se pudo copiar la ruta al portapapeles.";
        }
    }

    private void ProtectFocused()
    {
        if (FocusedRow is { } row)
            ProtectPath(row.FullPath);
    }

    private void InvalidateSimulation()
    {
        var hasScanRun = simulationRun is not (null or ManualSimulationRun or ProjectFolderSimulationRun);
        var hadSimulation = Preview is not null || hasScanRun;
        if (hasScanRun)
        {
            simulationRun = null;
            SimulateCommand.Cancel();
        }
        Preview = null;
        if (hadSimulation)
            ShowSimulationText("Vista previa descartada. Pulse Simular para revalidar la selección.");
    }

    private void NotifySimulationSlotChanged()
    {
        SimulateCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        NotifyCleanupCommands();
    }

    private void InvalidateFolder()
    {
        if (folderRun is null || ActiveProjectFolder is not null)
            return;
        folderRun = null;
        OpenFolderCommand.Cancel();
        StatusText = "Apertura descartada porque cambió el elemento activo.";
        SimulateCommand.NotifyCanExecuteChanged();
        NotifyCleanupCommands();
    }

    private void ShowSimulationText(string text)
    {
        simulationText = text;
        OnPropertyChanged(nameof(SimulationText));
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(HiddenSelectionCount));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(MarkSummaryText));
        OnPropertyChanged(nameof(ActionRows));
        SelectVisibleCommand.NotifyCanExecuteChanged();
        ToggleResultMarkCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
        SimulateCommand.NotifyCanExecuteChanged();
        NotifyCleanupCommands();
        NotifyRowActions();
    }

    private void NotifyRowActions()
    {
        OnPropertyChanged(nameof(FocusedMarkText));
        ToggleFocusedCommand.NotifyCanExecuteChanged();
        CopyFocusedCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        ProtectFocusedCommand.NotifyCanExecuteChanged();
    }

    private bool ResetScope(string? status)
    {
        var current = ++generation;
        RevokeProjectFolderAction();
        InvalidateManualScope();
        if (current != generation)
            return false;
        if (IsScanning)
        {
            IsScanning = false;
            if (current != generation)
                return false;
            AnalyzeCommand.Cancel();
        }
        if (current != generation)
            return false;
        ClearSnapshot();
        if (current != generation)
            return false;
        if (status is not null)
            StatusText = status;
        AnalyzeCommand.NotifyCanExecuteChanged();
        CancelScanCommand.NotifyCanExecuteChanged();
        return current == generation;
    }

    private bool SetScopeProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        var current = generation;
        OnPropertyChanging(propertyName);
        // A synchronous binding/observer may have invalidated the saved scope before
        // the assignment. Never re-publish data belonging to the retired generation.
        if (current != generation)
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return current == generation;
    }

    private void ClearSnapshot()
    {
        var current = generation;
        var optional = activeNpmScan;
        activeNpmScan = null;
        npmChecklistPending = false;
        optional?.Cancel();
        ClearNpmProject();
        if (current != generation)
            return;
        RevokeProjectFolderAction();
        publishingProjectFolders = default;
        SetProjectFolders([]);
        if (current != generation)
            return;
        InvalidateManualFiles();
        if (current != generation)
            return;
        if (diagnostics is not null)
        {
            ClearDiagnostics(current);
            if (current != generation)
                return;
        }
        InvalidateCleanup();
        completeRequest = null;
        completePlan = null;
        InvalidateSimulation();
        ClearMarks();
        rows = [];
        OnPropertyChanged(nameof(CategoryChoices));
        FocusedRow = null;
        Omissions = [];
        volumeProgress = null;
        Progress = default;
        OnPropertyChanged(nameof(ProgressText));
        RefreshFilters();
        ShowSimulationText("Marque elementos y pulse Simular para revalidar la selección.");
        if (current == generation)
            RetireProjectFolderReport();
    }

    private void ClearDiagnostics(long current)
    {
        // Invalidation commits before notifying observers, never after reentrant work.
        diagnostics = null;
        folderDiagnosisOwner = null;
        SetFolderReviewOffer(null, current);
        NotifyDiagnostics(current);
    }

    private void NotifyDiagnostics(long current)
    {
        OnPropertyChanged(nameof(Diagnostics));
        if (current == generation)
            OnPropertyChanged(nameof(HasDiagnostics));
        NotifyFolderReview(current);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        savedScope = null;
        ResetScope("Área de inspección cerrada.");
    }
}

// Keep the cell's explicit mark action separate from the grid's active row.
internal sealed class InspectionResultMarkButton : Button
{
    private bool pointerPress;
    private long ownershipVersion;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        // A recycled cell can leave and return to the same row before a request runs.
        if ((e.Property == DataContextProperty || e.Property == CommandParameterProperty || e.Property == CommandProperty) &&
            !ReferenceEquals(e.OldValue, e.NewValue))
            ownershipVersion++;
        base.OnPropertyChanged(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        pointerPress = true;
        try { base.OnMouseLeftButtonDown(e); }
        finally { pointerPress = false; }
    }

    protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        // Keep normal Button click/keyboard behavior, but decline the focus request made by a mouse press.
        if (pointerPress && ReferenceEquals(e.NewFocus, this))
            e.Handled = true;
        else
            base.OnPreviewGotKeyboardFocus(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LiteralNamePeer(this);

    private sealed class LiteralNamePeer(InspectionResultMarkButton owner) : ButtonAutomationPeer(owner), IInvokeProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        void IInvokeProvider.Invoke()
        {
            if (!IsEnabled())
                throw new ElementNotEnabledException();
            if (owner.CommandParameter is not InspectionRow row || !ReferenceEquals(row, owner.DataContext) ||
                owner.Command is not RelayCommand<InspectionRow> command)
                return;
            var version = owner.ownershipVersion;

            // Use the ordinary Button peer's asynchronous input priority, but bind
            // delivery to this ownership rather than reading the next row at click time.
            _ = owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!StillOwnsRow())
                    return;
                if (ListenerExists(AutomationEvents.InvokePatternOnInvoked))
                    RaiseAutomationEvent(AutomationEvents.InvokePatternOnInvoked);
                if (!StillOwnsRow())
                    return;
                owner.RaiseEvent(new RoutedEventArgs(ClickEvent, owner));
                // Click handlers run before the command and may themselves recycle the cell.
                if (StillOwnsRow() && command.CanExecute(row))
                    command.Execute(row);
            }));

            bool StillOwnsRow() => version == owner.ownershipVersion && owner.IsEnabled &&
                ReferenceEquals(owner.DataContext, row) && ReferenceEquals(owner.CommandParameter, row) &&
                ReferenceEquals(owner.Command, command);
        }

        // An underscore in a file path is literal, not an access-key marker.
        protected override string GetNameCore()
        {
            var name = AutomationProperties.GetName(owner);
            return string.IsNullOrEmpty(name) ? base.GetNameCore() : name;
        }
    }
}

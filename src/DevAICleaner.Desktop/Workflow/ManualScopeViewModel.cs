using System.Collections.Immutable;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private readonly WindowsScanner? manualScanner;
    private ManualScopeKind scopeKind;
    private string volumeInput = "";
    private ManualScanPreparation? prepared;
    private bool preparing;
    private string? volumeProgress;
    private string? selectedProjectRoot;
    private readonly HashSet<string> explicitlyPickedRoots = new(StringComparer.Ordinal);

    public string? SelectedProjectRoot
    {
        get => selectedProjectRoot;
        set
        {
            if (SetProperty(ref selectedProjectRoot, value))
                FocusProjectCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanFocusProject() => !disposed && PreferencesReady && manualScanner is not null &&
        savedScope is null && IsFolderScope && Roots.Length > 1 &&
        Roots.All(explicitlyPickedRoots.Contains) &&
        SelectedProjectRoot is { } selected && Roots.Contains(selected, StringComparer.Ordinal) &&
        !IsScanning && !preparing && !manualPickActive && !checkingDiagnosticFolder &&
        !CopyFocusedCommand.IsRunning && folderRun is null &&
        simulationRun is null && cleanupRun is null && ActiveProjectFolder is null;

    private void FocusProject()
    {
        if (!CanFocusProject() || SelectedProjectRoot is not { } selected)
            return;
        SetScopeSelection(ManualScopeKind.Folders, [selected]);
        explicitlyPickedRoots.Add(selected);
        mode = CleanMode.AiDev;
        if (!ResetScope("Solo se conservará la carpeta elegida. Revise el alcance y vuelva a analizar."))
        {
            OnPropertyChanged(nameof(Mode));
            OnPropertyChanged(nameof(ModeGuide));
            return;
        }
        SelectedProjectRoot = null;
        OnPropertyChanged(nameof(Mode));
        NotifyScopeSelection();
    }

    public AsyncRelayCommand PrepareScopeCommand { get; }
    public bool CanChooseScope => manualScanner is not null;
    public bool IsFolderScope => ScopeKind == ManualScopeKind.Folders;
    public bool IsVolumeScope => ScopeKind == ManualScopeKind.Volumes;

    public IReadOnlyList<InspectionOption<ManualScopeKind>> ScopeChoices { get; } =
        [new(ManualScopeKind.Folders, "Carpetas"), new(ManualScopeKind.Volumes, "Unidades"),
            new(ManualScopeKind.WholeComputer, "Toda la PC")];

    public ManualScopeKind ScopeKind
    {
        get => scopeKind;
        set
        {
            if (disposed || !CanChooseScope || !Enum.IsDefined(value) || scopeKind == value)
                return;
            SetScopeSelection(value, []);
            ResetScope("Alcance cambiado. Revíselo antes de analizar.");
            NotifyScopeSelection();
        }
    }

    private void SetScopeSelection(ManualScopeKind kind, ImmutableArray<string> folders)
    {
        savedScope = null;
        explicitlyPickedRoots.Clear();
        scopeKind = kind;
        roots = folders;
        volumeInput = "";
    }

    private void NotifyScopeSelection()
    {
        OnPropertyChanged(nameof(ScopeKind));
        OnPropertyChanged(nameof(Roots));
        OnPropertyChanged(nameof(VolumeInput));
        OnPropertyChanged(nameof(IsFolderScope));
        OnPropertyChanged(nameof(IsVolumeScope));
        OnPropertyChanged(nameof(ModeGuide));
    }

    public string VolumeInput
    {
        get => volumeInput;
        set
        {
            var next = value ?? "";
            if (disposed || !IsVolumeScope || volumeInput == next)
                return;
            volumeInput = next;
            ResetScope("Unidades actualizadas. Revise el alcance antes de analizar.");
            OnPropertyChanged();
        }
    }

    public ImmutableArray<string> EffectiveScope => prepared is null ? [] :
        [.. prepared.Roots.Select(root => root.Omission is { } omission
            ? $"{root.Selection} — omitida: {InspectionText.For(omission)}"
            : root.Selection.Equals(root.SearchPath, StringComparison.OrdinalIgnoreCase)
                ? root.Selection : $"{root.Selection} → {root.SearchPath}")];

    private string[] VolumeSelections() => VolumeInput.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private bool CanPrepareScope() => !disposed && PreferencesReady && CanChooseScope && !IsScanning && !preparing &&
        (IsFolderScope ? !Roots.IsEmpty : !IsVolumeScope || VolumeSelections().Length is > 0 and <= 128);

    private async Task PrepareScopeAsync(CancellationToken token)
    {
        if (!CanPrepareScope() || manualScanner is null)
            return;
        var current = ++generation;
        var request = new ManualScanRequest(Mode, ScopeKind, IsFolderScope ? Roots : IsVolumeScope ? VolumeSelections() : null,
            sessionSettings);
        preparing = true;
        prepared = null;
        ClearSnapshot();
        if (current != generation)
            return;
        NotifyEffectiveScope();
        if (current != generation)
            return;
        StatusText = "Verificando el alcance, sin buscar archivos…";
        try
        {
            if (current != generation || !await CheckPreferencesAsync(token) || current != generation ||
                !await CheckSavedScopeAsync(current, token) || current != generation)
                return;
            var preview = preferences?.Snapshot is { } snapshot
                ? await manualScanner.PrepareCatalogManualAsync(request, snapshot.Catalog, token)
                : await manualScanner.PrepareManualAsync(request, token);
            if (current != generation || token.IsCancellationRequested ||
                !await CheckPreferencesAsync(token) || current != generation ||
                !await CheckSavedScopeAsync(current, token) || current != generation)
                return;
            if (savedScope is { } source && preview.Plan is not null &&
                !manualScanner.IsApprovedRootPlan(preview.Plan, source.Selection))
            {
                RetireSavedScope(source);
                return;
            }
            prepared = preview;
            StatusText = preview.Status switch
            {
                ScanStatus.Complete => "Alcance verificado. Pulse Analizar para iniciar la inspección.",
                ScanStatus.Partial => "Alcance con omisiones. Revise la lista antes de analizar.",
                _ when preview.Failure is { } reason => $"{InspectionText.For(reason)}.",
                _ => "No hay carpetas o unidades que se puedan inspeccionar en este alcance."
            };
        }
        catch (Exception)
        {
            if (current == generation)
                StatusText = "No se pudo verificar el alcance. No se inició ningún análisis.";
        }
        finally
        {
            if (current == generation)
            {
                preparing = false;
                NotifyEffectiveScope();
            }
        }
    }

    private void InvalidateManualScope()
    {
        if (preparing)
        {
            preparing = false;
            PrepareScopeCommand.Cancel();
        }
        prepared = null;
        NotifyEffectiveScope();
    }

    private void NotifyEffectiveScope()
    {
        OnPropertyChanged(nameof(EffectiveScope));
        PrepareScopeCommand.NotifyCanExecuteChanged();
        AnalyzeCommand.NotifyCanExecuteChanged();
    }

    private void SetVolumeProgress(ManualScanProgress value)
    {
        volumeProgress = value is { Selection: not null, RootCount: > 0 }
            ? $"Unidad {value.RootIndex:N0}/{value.RootCount:N0}: {value.Selection}" : null;
        Progress = value.Totals;
        OnPropertyChanged(nameof(ProgressText));
    }
}

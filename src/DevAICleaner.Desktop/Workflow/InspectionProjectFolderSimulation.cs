using System.Collections.Immutable;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private static readonly TimeSpan ProjectFolderSimulationBudget = TimeSpan.FromSeconds(5);
    private long projectFolderMarkRevision;
    private string? projectFolderSimulationResults;

    private sealed class ProjectFolderSimulationRun : IDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        internal CancellationToken Token => lifetime.Token;
        internal void Cancel() => lifetime.Cancel();
        public void Dispose() => lifetime.Dispose();
    }

    public AsyncRelayCommand SimulateMarkedProjectFoldersCommand { get; }
    public RelayCommand CancelProjectFolderSimulationCommand { get; }
    public bool IsProjectFolderSimulationRunning => simulationRun is ProjectFolderSimulationRun;
    public string? ProjectFolderSimulationResults => projectFolderSimulationResults;
    public string ProjectFolderSimulationGuidance => IsProjectFolderSimulationRunning
        ? "Comprobando las carpetas marcadas en solo lectura…"
        : GetProjectFolderSimulationRefusal(out _, out _) ??
            "La simulación compara las carpetas marcadas con el análisis. No autoriza ninguna acción.";

    private bool CanSimulateMarkedProjectFolders() => GetProjectFolderSimulationRefusal(out _, out _) is null;

    private string? GetProjectFolderSimulationRefusal(out string project,
        out ImmutableArray<DotnetCleanupFolderEvidence> selected)
    {
        project = "";
        selected = [];
        if (Roots is not [var root] || !explicitlyPickedRoots.Contains(root))
            return "Para simular, elija y analice un solo proyecto.";
        if (!OwnsProjectFolderChecklist() || preferences?.Snapshot is null || projectFolderServices is null ||
            prepared is not { Status: ScanStatus.Complete, Roots: [{ Omission: null, SearchPath: { } path }], Plan: { } plan } ||
            !ReferenceEquals(completePlan, plan))
            return "Revise el alcance del proyecto y complete el análisis antes de simular.";
        if (IsScanning || preparing || simulationRun is not null || folderRun is not null || cleanupRun is not null)
            return "Espere a que termine la operación en curso.";

        var marked = projectFolderRows.Where(row => row.IsChecked).ToArray();
        if (marked.Length == 0)
            return "Marque al menos una carpeta compatible para simular.";

        // Findings already hold the exact whole bin or restore-only obj from FindProjectFoldersAsync.
        // Do not pick a supported subset or accept an overlapping checklist target.
        if (marked.Any(row => row.Finding is not { } finding || finding.ProjectPath != path ||
            projectFolderRows.Any(other => !ReferenceEquals(row, other) && PathsOverlap(row.FullPath, other.FullPath))))
            return "Desmarque las rutas de solo inspección o superpuestas. Solo se pueden simular bin completo y obj de restauración.";

        project = path;
        selected = [.. marked.Select(row => row.Finding!)];
        return null;
    }

    private async Task SimulateMarkedProjectFoldersAsync()
    {
        if (GetProjectFolderSimulationRefusal(out var project, out var selected) is not null)
            return;

        var current = generation;
        var revision = projectFolderMarkRevision;
        var plan = completePlan!;
        var catalog = preferences!.Snapshot;
        using var run = new ProjectFolderSimulationRun();
        using var elapsed = new CancellationTokenSource(ProjectFolderSimulationBudget, clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(run.Token, elapsed.Token);
        var token = budget.Token;
        simulationRun = run;
        try
        {
            ClearProjectFolderSimulationResults();
            NotifySimulationSlotChanged();
            ImmutableArray<DotnetCleanupFolderEvidence> currentFindings = [];
            try
            {
                if (!OwnsRun())
                    return;
                if (await CheckPreferencesAsync(token) && OwnsRun() && !token.IsCancellationRequested)
                {
                    // This is the bounded read-only search, not the action admission observer.
                    var findings = await FindProjectFoldersAsync(plan, project, token).WaitAsync(token);
                    if (OwnsRun() && !token.IsCancellationRequested && await CheckPreferencesAsync(token))
                        currentFindings = findings;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }

            if (!OwnsRun())
                return;
            var report = FormatProjectFolderSimulation(selected, currentFindings);
            // A timer can expire even if the final preference check returned true.
            projectFolderSimulationResults = token.IsCancellationRequested
                ? FormatProjectFolderSimulation(selected, []) : report;
            OnPropertyChanged(nameof(ProjectFolderSimulationResults));
        }
        finally
        {
            if (ReferenceEquals(simulationRun, run))
            {
                simulationRun = null;
                NotifySimulationSlotChanged();
            }
        }

        bool OwnsRun() => ReferenceEquals(simulationRun, run) && !run.Token.IsCancellationRequested &&
            current == generation && revision == projectFolderMarkRevision && OwnsProjectFolderChecklist() &&
            ReferenceEquals(completePlan, plan) && ReferenceEquals(preferences?.Snapshot, catalog);
    }

    private static string FormatProjectFolderSimulation(ImmutableArray<DotnetCleanupFolderEvidence> selected,
        ImmutableArray<DotnetCleanupFolderEvidence> currentFindings)
    {
        var exact = currentFindings.ToLookup(finding => finding.FullPath, StringComparer.Ordinal);
        return string.Join('\n', selected.Select(original =>
        {
            var outcome = exact[original.FullPath].Take(2).ToArray() is [var observed]
                ? original.Matches(observed) ? "Coincide con el análisis" : "Ya no coincide"
                : "No se pudo verificar";
            return $"{original.FullPath}\n{outcome}";
        }));
    }

    private void InvalidateProjectFolderSimulation()
    {
        ++projectFolderMarkRevision;
        var run = simulationRun as ProjectFolderSimulationRun;
        if (run is not null)
            simulationRun = null;
        ClearProjectFolderSimulationResults();
        if (run is not null)
        {
            run.Cancel();
            NotifySimulationSlotChanged();
        }
    }

    private void ClearProjectFolderSimulationResults()
    {
        if (projectFolderSimulationResults is null)
            return;
        projectFolderSimulationResults = null;
        OnPropertyChanged(nameof(ProjectFolderSimulationResults));
    }

    private void NotifyProjectFolderSimulationCommands()
    {
        SimulateMarkedProjectFoldersCommand.NotifyCanExecuteChanged();
        CancelProjectFolderSimulationCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsProjectFolderSimulationRunning));
        OnPropertyChanged(nameof(ProjectFolderSimulationGuidance));
    }
}

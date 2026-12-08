using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed record InspectionProjectFolderServices(
    Func<ManualScanPlan, CancellationToken, Task<ImmutableArray<DotnetCleanupFolderEvidence>>> Find,
    InspectionProjectFolderCleanup Review,
    Func<ManualScanPlan, ProjectFolderSnapshot, ManualPermanentCommitGate, Func<bool>, CancellationToken,
        Task<ProjectFolderPermanentResult>> Delete);

internal sealed partial class InspectionViewModel
{
    private readonly InspectionProjectFolderServices? projectFolderServices;
    private readonly Func<ProjectFolderConfirmation, bool>? presentProjectFolder;
    private ImmutableArray<DotnetCleanupFolderEvidence> projectFolders = [];
    private long projectFolderGeneration;
    private CancellationToken publishingProjectFolders;
    private DotnetCleanupFolderEvidence? selectedProjectFolder;
    private bool projectFolderViewAttached;
    private string? projectFolderActionReport;

    // Shares the existing slot for folder opening; file review and simulation already
    // require that slot to be free. Keep it until native completion, even after revocation.
    private sealed class ProjectFolderRun : CancellationTokenSource { }
    private ProjectFolderRun? ActiveProjectFolder => folderRun as ProjectFolderRun;

    public AsyncRelayCommand ReviewProjectFolderPermanentCommand { get; }
    public RelayCommand StopProjectFolderCommand { get; }
    public ImmutableArray<DotnetCleanupFolderEvidence> ProjectFolders => projectFolders;
    public bool HasProjectFolderPanel => !projectFolders.IsEmpty || ProjectFolderActionReport is not null;
    public string? ProjectFolderActionReport => projectFolderActionReport;
    public bool IsProjectFolderActionRunning => ActiveProjectFolder is not null;

    public DotnetCleanupFolderEvidence? SelectedProjectFolder
    {
        get => selectedProjectFolder;
        set
        {
            var next = projectFolders.Any(item => ReferenceEquals(item, value)) ? value : null;
            if (ReferenceEquals(next, selectedProjectFolder))
                return;
            RevokeProjectFolderAction();
            selectedProjectFolder = next;
            OnPropertyChanged();
            ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
        }
    }

    internal void SetProjectFolderViewAttached(bool attached)
    {
        if (projectFolderViewAttached == attached)
            return;
        projectFolderViewAttached = attached;
        if (!attached)
        {
            RevokeProjectFolderAction();
            SelectedProjectFolder = null;
        }
        ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
    }

    internal void RevokeProjectFolderAction()
    {
        ActiveProjectFolder?.Cancel();
        projectFolderServices?.Review.Revoke();
    }

    private async Task<ImmutableArray<DotnetCleanupFolderEvidence>> FindProjectFoldersAsync(ManualScanPlan plan,
        string project, CancellationToken token)
    {
        try
        {
            var findings = await projectFolderServices!.Find(plan, token);
            return token.IsCancellationRequested ? [] : [.. findings.Where(IsExactProjectRoot)];
        }
        catch (Exception) { return []; } // Supplemental evidence never replaces the earlier report.

        bool IsExactProjectRoot(DotnetCleanupFolderEvidence finding)
        {
            var name = finding.Kind switch
            {
                DotnetCleanupFolderKind.Bin => "bin",
                DotnetCleanupFolderKind.RestoreObj => "obj",
                _ => null
            };
            return name is not null && finding.ProjectPath == project && finding.SearchRoot == project &&
                finding.FullPath == Path.Combine(project, name) &&
                finding.Entries is [{ RelativePath: "", Directory: true }, ..];
        }
    }

    private void SetProjectFolders(ImmutableArray<DotnetCleanupFolderEvidence> findings)
    {
        if (projectFolders.IsEmpty && findings.IsEmpty)
            return;
        projectFolderGeneration = generation;
        projectFolders = findings;
        selectedProjectFolder = null;
        OnPropertyChanged(nameof(ProjectFolders));
        OnPropertyChanged(nameof(SelectedProjectFolder));
        OnPropertyChanged(nameof(HasProjectFolderPanel));
        ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
    }

    private bool CanReviewProjectFolderPermanent() => !disposed && projectFolderViewAttached &&
        projectFolderServices is not null && presentProjectFolder is not null &&
        preferences?.Snapshot is not null && completePlan is not null && !cancelRequested &&
        projectFolderGeneration == generation && !publishingProjectFolders.IsCancellationRequested &&
        Mode == CleanMode.AiDev && IsFolderScope && savedScope is null && selectedProjectFolder is not null &&
        !IsScanning && !preparing && !manualPickActive && !checkingDiagnosticFolder &&
        cleanupRun is null && folderRun is null && simulationRun is null;

    private async Task ReviewProjectFolderPermanentAsync()
    {
        if (!CanReviewProjectFolderPermanent() || selectedProjectFolder is not { } finding)
            return;

        using var run = new ProjectFolderRun();
        folderRun = run;
        var current = generation;
        var token = run.Token;
        var catalog = preferences!.Snapshot!;
        var selection = new ProjectFolderReviewSelection(completePlan!, finding, token, catalog);
        var services = projectFolderServices!;
        const CleanupAction action = CleanupAction.PermanentDelete;
        var explicitConsent = false;
        var handoff = false;
        ProjectFolderPermanentResult? outcome = null;
        try
        {
            Publish("Verificando la carpeta para su revisión…");
            NotifyProjectFolderRun();
            if (!await CheckCurrentAsync())
                return;
            var review = await services.Review.PrepareAsync(selection, action);
            if (review is null || !await CheckCurrentAsync())
                return;

            var approved = await services.Review.ConfirmAsync(review, selection, action,
                presentation => explicitConsent = presentProjectFolder!(presentation));
            if (approved is not { Action: action } || !await CheckCurrentAsync())
                return;

            Publish("Eliminación permanente en curso. Se espera el resultado de la operación.");
            if (!OwnsReview())
                return;

            // T10 does checked disk/manifest work inside this synchronous turn. Never
            // dispatch it to WPF. Revocation cancels the exact token read by the native
            // gate and its final checkpoint before disposition, including later turns.
            handoff = true;
            var turns = 0;
            outcome = await services.Delete(approved.Plan, approved.Snapshot, admit =>
            {
                if (token.IsCancellationRequested || !services.Review.IsUnexpired(approved))
                    return;
                Interlocked.Increment(ref turns);
                admit();
            }, () => services.Review.IsUnexpired(approved), token);
            if (Volatile.Read(ref turns) == 0 && outcome.Value.Status == ProjectFolderPermanentStatus.Deleted)
                outcome = new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified, 0);
        }
        catch (Exception)
        {
            if (handoff)
                outcome = new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified, 0);
        }
        finally
        {
            try
            {
                if (outcome is { } result)
                {
                    PublishOutcome(result);
                    RetireAfterHandoff(result.Status);
                }
                else
                    Publish(token.IsCancellationRequested || explicitConsent
                        ? "Solicitud revocada o no validada. No se inició la eliminación."
                        : "No se confirmó la eliminación: se canceló la revisión o la carpeta no se pudo verificar. No se inició la eliminación.");
            }
            finally
            {
                RevokeProjectFolderAction();
                folderRun = null;
                NotifyProjectFolderRun();
            }
        }

        bool OwnsReview() => !disposed && !token.IsCancellationRequested && !publishingProjectFolders.IsCancellationRequested &&
            projectFolderViewAttached &&
            ReferenceEquals(ActiveProjectFolder, run) && generation == current &&
            ReferenceEquals(completePlan, selection.Plan) && ReferenceEquals(preferences?.Snapshot, catalog) &&
            ReferenceEquals(selectedProjectFolder, finding);

        async Task<bool> CheckCurrentAsync() => OwnsReview() && await CheckPreferencesAsync(token) && OwnsReview();

        void Publish(string status)
        {
            projectFolderActionReport = $"{finding.FullPath}\n{status}";
            OnPropertyChanged(nameof(ProjectFolderActionReport));
            OnPropertyChanged(nameof(HasProjectFolderPanel));
        }

        void PublishOutcome(ProjectFolderPermanentResult result)
        {
            var status = result.Status switch
            {
                ProjectFolderPermanentStatus.Deleted => "Carpeta eliminada permanentemente.",
                ProjectFolderPermanentStatus.Refused => "Eliminación rechazada.",
                ProjectFolderPermanentStatus.Partial => "Eliminación parcial. Pueden quedar archivos o subcarpetas.",
                _ => "Resultado indeterminado. No se pudo comprobar el resultado completo."
            };
            var reason = result.Detail is { } detail ? InspectionText.For(detail) : result.Reason switch
            {
                ManualPermanentReason.None => null,
                ManualPermanentReason.Cancelled or ManualPermanentReason.CommitRefused => "La autorización dejó de estar vigente",
                ManualPermanentReason.PolicyChanged or ManualPermanentReason.PolicyUnavailable => "No se pudieron verificar las protecciones vigentes",
                ManualPermanentReason.Busy => "Hay otra operación en curso",
                ManualPermanentReason.CompletionUnverified => null,
                _ => "No se pudo completar la comprobación o la operación"
            };
            Publish($"{status} Entradas eliminadas y confirmadas: {result.ConfirmedRemoved:N0}." +
                (reason is null ? "" : $" {reason}.") + " Vuelva a analizar para ver el estado actual.");
        }

        void RetireAfterHandoff(ProjectFolderPermanentStatus status)
        {
            if (disposed || generation != current)
                return;
            if (status == ProjectFolderPermanentStatus.Refused)
                SetProjectFolders([]);
            else
                ResetScope("El estado del contenido puede haber cambiado. Revise el alcance y vuelva a analizar.");
        }
    }

    private void NotifyProjectFolderRun()
    {
        OnPropertyChanged(nameof(IsProjectFolderActionRunning));
        StopProjectFolderCommand.NotifyCanExecuteChanged();
        NotifyCleanupState();
    }
}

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
    private long projectFolderGeneration;
    private CancellationToken publishingProjectFolders;
    private bool projectFolderViewAttached;
    internal sealed record ProjectFolderReport(string Text, long? ScopeGeneration)
    {
        public bool IsFromPriorScope => ScopeGeneration is null;
    }

    private ProjectFolderReport? projectFolderOutcome;

    // Shares the existing slot for folder opening; file review and simulation already
    // require that slot to be free. Keep it until native completion, even after revocation.
    private sealed class ProjectFolderRun : CancellationTokenSource { }
    private ProjectFolderRun? ActiveProjectFolder => folderRun as ProjectFolderRun;

    public AsyncRelayCommand ReviewProjectFolderPermanentCommand { get; }
    public AsyncRelayCommand ReviewProjectFolderRecycleCommand { get; }
    public RelayCommand StopProjectFolderCommand { get; }
    public bool HasProjectFolderPanel => !projectFolderRows.IsEmpty || ProjectFolderActionReport is not null;
    public string? ProjectFolderActionReport => projectFolderOutcome?.Text;
    public ProjectFolderReport? ProjectFolderOutcome => projectFolderOutcome;
    public bool IsProjectFolderActionRunning => ActiveProjectFolder is not null;

    internal void SetProjectFolderViewAttached(bool attached)
    {
        if (projectFolderViewAttached == attached)
            return;
        projectFolderViewAttached = attached;
        if (!attached)
            InvalidateProjectFolderPreview(); // Keep marks, but retire the preview and any live action.
        else
            NotifyProjectFolderCommands();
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

    private bool CanStartProjectFolderAction() => OwnsProjectFolderChecklist() &&
        projectFolderServices is not null && presentProjectFolder is not null &&
        preferences?.Snapshot is not null &&
        !IsScanning && !preparing && !manualPickActive && !checkingDiagnosticFolder &&
        cleanupRun is null && folderRun is null && simulationRun is null;

    private bool CanReviewProjectFolderPermanent() => CanStartProjectFolderAction() &&
        projectFolderPreview is { Findings.IsEmpty: false };

    private bool CanReviewProjectFolderRecycle() => CanStartProjectFolderAction() &&
        projectFolderServices!.Review.CanRecycle && projectFolderPreview is { } preview &&
        (preview.Findings.Length == 1 || Roots.Length == 1 && preview.Findings is
            [{ Kind: DotnetCleanupFolderKind.Bin }, { Kind: DotnetCleanupFolderKind.RestoreObj }]) &&
        preview.Paths.Length == preview.Findings.Length &&
        preview.Findings.All(finding => preview.Paths.Contains(finding.FullPath, StringComparer.Ordinal));

    private async Task ReviewProjectFolderRecycleAsync()
    {
        if (!CanReviewProjectFolderRecycle() || projectFolderPreview is not { } preview)
            return;
        var paths = preview.Findings.Select(finding => finding.FullPath).ToArray();
        var path = string.Join('\n', paths);

        using var run = new ProjectFolderRun();
        folderRun = run;
        var current = generation;
        var plan = completePlan!;
        var catalog = preferences!.Snapshot!;
        var workflow = projectFolderServices!.Review;
        var token = run.Token;
        var declined = false;
        var confirmed = false;
        var results = new ProjectFolderRecycleResult?[paths.Length];
        try
        {
            PublishProjectFolderReport($"{path}\nVerificando la carpeta para su traslado a la Papelera…", current);
            NotifyProjectFolderRun();
            if (!await CheckCurrentAsync())
                return;
            if (paths.Length > 1)
            {
                results = await workflow.RecyclePairAsync(plan, preview.Findings, token,
                    async presentation => await CheckCurrentAsync() && Confirm(presentation), CheckCurrentAsync);
                return;
            }
            var review = await workflow.PrepareRecycleAsync(plan, preview.Findings, token);
            if (review is null || !await CheckCurrentAsync())
                return;
            results[0] = await workflow.ConfirmRecycleAsync(review, path, Confirm);
        }
        catch (Exception)
        {
            if (confirmed)
                results[0] = new(ProjectFolderRecycleStatus.Indeterminate);
        }
        finally
        {
            Finish();
        }

        bool Confirm(ProjectFolderConfirmation presentation)
        {
            if (!OwnsReview() || presentation.Action != CleanupAction.Recycle || presentation.FullPath != path)
                return false;
            declined = !presentProjectFolder!(presentation);
            if (declined || !OwnsReview())
                return false;
            PublishProjectFolderReport($"{path}\nTraslado a la Papelera en curso. Se espera el resultado de la operación.", current);
            return confirmed = OwnsReview();
        }

        string Describe(ProjectFolderRecycleResult? outcome)
        {
            if (outcome is null && paths.Length > 1 && !declined)
                return "No se procesó la carpeta. No se reintentará automáticamente.";
            var result = outcome ?? new ProjectFolderRecycleResult(ProjectFolderRecycleStatus.NotHandedOff);
            var status = result.Status switch
            {
                ProjectFolderRecycleStatus.Recycled => "Carpeta movida a la Papelera.",
                ProjectFolderRecycleStatus.RefusedOriginalVerified => "Traslado a la Papelera rechazado. Se verificó que la carpeta original está intacta.",
                ProjectFolderRecycleStatus.NotHandedOff when declined => "No se confirmó el traslado a la Papelera. No se envió la carpeta a Windows.",
                ProjectFolderRecycleStatus.NotHandedOff => "Solicitud revocada o no validada. No se envió la carpeta a la Papelera.",
                _ => "Resultado indeterminado. No se pudo comprobar el resultado del traslado a la Papelera."
            };
            return status + (result.PreflightDetail is { } detail ? $"\n{detail}" : "") +
                (result.Status is ProjectFolderRecycleStatus.Recycled ? "" : "\nNo se reintentará automáticamente.");
        }

        void Finish()
        {
            try
            {
                PublishProjectFolderReport(string.Join("\n\n", paths.Select((item, index) =>
                    item + "\n" + Describe(results[index]))), current);
                if (!disposed && generation == current)
                {
                    if (results.Any(result => result?.Status is ProjectFolderRecycleStatus.Recycled or ProjectFolderRecycleStatus.Indeterminate))
                        ResetScope("El estado del contenido puede haber cambiado. Revise el alcance y vuelva a analizar.");
                    else if (confirmed)
                        SetProjectFolders([]);
                    else
                        InvalidateProjectFolderPreview();
                }
            }
            finally
            {
                RevokeProjectFolderAction();
                folderRun = null;
                NotifyProjectFolderRun();
            }
        }

        bool OwnsReview() => !token.IsCancellationRequested && OwnsProjectFolderChecklist() &&
            ReferenceEquals(ActiveProjectFolder, run) && generation == current &&
            ReferenceEquals(completePlan, plan) && ReferenceEquals(preferences?.Snapshot, catalog) &&
            ReferenceEquals(projectFolderPreview, preview);

        async Task<bool> CheckCurrentAsync() => OwnsReview() && await CheckPreferencesAsync(token) && OwnsReview();
    }

    private async Task ReviewProjectFolderPermanentAsync()
    {
        if (!CanReviewProjectFolderPermanent() || projectFolderPreview is not { } preview)
            return;

        using var run = new ProjectFolderRun();
        folderRun = run;
        var current = generation;
        var token = run.Token;
        var catalog = preferences!.Snapshot!;
        var plan = completePlan!;
        var services = projectFolderServices!;
        var findings = preview.Findings;
        const CleanupAction action = CleanupAction.PermanentDelete;
        const string pending = "Pendiente. No se inició la eliminación.";
        const string revoked = "Solicitud revocada o no validada. No se inició la eliminación.";
        const string unavailable = "No se pudo verificar la carpeta. No se inició la eliminación.";
        const string checking = "Verificando la carpeta para su revisión…";
        var statuses = findings.Select(_ => pending).ToArray();
        var comparisons = new ProjectFolderSnapshot?[findings.Length];
        string? note = "La solicitud se detuvo. No se reintentará automáticamente.";
        var index = 0;
        var handoff = false;
        var contentMayHaveChanged = false;
        try
        {
            Publish("Verificando las carpetas seleccionadas…");
            NotifyProjectFolderRun();
            if (findings.Length > 1)
            {
                for (index = 0; index < findings.Length; index++)
                {
                    if (!await CheckCurrentAsync())
                        return;
                    statuses[index] = checking;
                    comparisons[index] = await services.Review.CompareAsync(new(plan, findings[index], token, catalog), action);
                    if (!OwnsReview())
                    {
                        statuses[index] = revoked;
                        return;
                    }
                    if (comparisons[index] is null)
                    {
                        statuses[index] = unavailable;
                        note = "No se inició ninguna eliminación. Desmarque la carpeta no verificada y vuelva a revisar.";
                        return;
                    }
                    statuses[index] = pending;
                }
            }

            for (index = 0; index < findings.Length; index++)
            {
                if (!await CheckCurrentAsync())
                    return;
                var selection = new ProjectFolderReviewSelection(plan, findings[index], token, catalog, comparisons[index]);
                statuses[index] = checking;
                Publish();
                if (!OwnsReview())
                {
                    statuses[index] = revoked;
                    return;
                }
                var review = await services.Review.PrepareAsync(selection, action);
                if (review is null || !await CheckCurrentAsync())
                {
                    statuses[index] = OwnsReview() ? unavailable : revoked;
                    return;
                }

                var explicitConsent = false;
                var approved = await services.Review.ConfirmAsync(review, selection, action,
                    presentation => OwnsReview() && (explicitConsent = presentProjectFolder!(presentation)));
                if (approved is not { Action: action } || !await CheckCurrentAsync())
                {
                    statuses[index] = !OwnsReview() || explicitConsent ? revoked
                        : "No se confirmó la eliminación: se canceló la revisión o la carpeta no se pudo verificar. No se inició la eliminación.";
                    return;
                }

                statuses[index] = "Eliminación permanente en curso. Se espera el resultado de la operación.";
                Publish();
                if (!OwnsReview())
                {
                    statuses[index] = revoked;
                    return;
                }

                // Each folder gets a fresh one-use native observation. The batch slot
                // remains held, but the preceding root can never grant another turn.
                handoff = true;
                var result = await DeleteReviewedRootAsync(approved);
                contentMayHaveChanged |= result.Status != ProjectFolderPermanentStatus.Refused;
                statuses[index] = DescribeOutcome(result);
                Publish();
                if (result.Status != ProjectFolderPermanentStatus.Deleted || !OwnsReview())
                    return;
            }
            note = null;
        }
        catch (Exception)
        {
            if (index < statuses.Length && statuses[index] == checking)
                statuses[index] = revoked;
        }
        finally
        {
            try
            {
                if (findings.Length == 1 && statuses[0] == pending)
                    statuses[0] = revoked;
                Publish(note);
                if (!disposed && generation == current)
                {
                    if (contentMayHaveChanged)
                        ResetScope("El estado del contenido puede haber cambiado. Revise el alcance y vuelva a analizar.");
                    else if (handoff)
                        SetProjectFolders([]);
                    else if (findings.Length > 1)
                        InvalidateProjectFolderPreview(); // Keep the marks so the user can correct the set.
                }
            }
            finally
            {
                RevokeProjectFolderAction();
                folderRun = null;
                NotifyProjectFolderRun();
            }
        }

        bool OwnsReview() => !token.IsCancellationRequested && OwnsProjectFolderChecklist() &&
            ReferenceEquals(ActiveProjectFolder, run) && generation == current &&
            ReferenceEquals(completePlan, plan) && ReferenceEquals(preferences?.Snapshot, catalog) &&
            ReferenceEquals(projectFolderPreview, preview);

        async Task<bool> CheckCurrentAsync() => OwnsReview() && await CheckPreferencesAsync(token) && OwnsReview();

        void Publish(string? summary = null)
        {
            PublishProjectFolderReport(string.Join("\n\n", findings.Select((finding, i) => $"{finding.FullPath}\n{statuses[i]}"))
                + (summary is null ? "" : $"\n\n{summary}"), current);
        }

        async Task<ProjectFolderPermanentResult> DeleteReviewedRootAsync(ValidatedProjectFolderRequest approved)
        {
            var accepting = 1;
            try
            {
                var turns = 0;
                var result = await services.Delete(approved.Plan, approved.Snapshot, admit =>
                {
                    // This turn runs off the dispatcher and reads no mutable WPF state.
                    if (!HasLiveConsent())
                        return;
                    Interlocked.Increment(ref turns);
                    admit();
                }, HasLiveConsent, token).ConfigureAwait(false);
                return result.Status switch
                {
                    ProjectFolderPermanentStatus.Deleted when Volatile.Read(ref turns) > 0 &&
                        result.ConfirmedRemoved == approved.Snapshot.Tree.Entries.Length &&
                        result.Reason == ManualPermanentReason.None => result,
                    ProjectFolderPermanentStatus.Refused when result.ConfirmedRemoved == 0 => result,
                    ProjectFolderPermanentStatus.Partial or ProjectFolderPermanentStatus.Indeterminate => result,
                    _ => new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified,
                        result.ConfirmedRemoved)
                };
            }
            catch (Exception)
            {
                return new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified, 0);
            }
            finally { Volatile.Write(ref accepting, 0); }

            bool HasLiveConsent() => Volatile.Read(ref accepting) != 0 && !token.IsCancellationRequested &&
                services.Review.IsUnexpired(approved);
        }

        static string DescribeOutcome(ProjectFolderPermanentResult result)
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
            return $"{status} Entradas eliminadas y confirmadas: {result.ConfirmedRemoved:N0}." +
                (reason is null ? "" : $" {reason}.") + " Vuelva a analizar para ver el estado actual.";
        }
    }

    private void PublishProjectFolderReport(string report, long sourceGeneration)
    {
        projectFolderOutcome = new(report, sourceGeneration == generation ? sourceGeneration : null);
        OnPropertyChanged(nameof(ProjectFolderOutcome));
        OnPropertyChanged(nameof(HasProjectFolderPanel));
    }

    private void RetireProjectFolderReport()
    {
        if (projectFolderOutcome is not { ScopeGeneration: { } source } report || source == generation)
            return;

        // Keep the receipt verbatim; only its association with the current snapshot expires.
        projectFolderOutcome = report with { ScopeGeneration = null };
        OnPropertyChanged(nameof(ProjectFolderOutcome));
    }

    private void NotifyProjectFolderRun()
    {
        OnPropertyChanged(nameof(IsProjectFolderActionRunning));
        StopProjectFolderCommand.NotifyCanExecuteChanged();
        NotifyCleanupState();
    }
}

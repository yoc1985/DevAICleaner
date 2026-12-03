using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Cleanup;

internal sealed class PermanentCleanupOperation(WindowsScanner scanner) : IManualCleanupOperation
{
    public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) =>
        !item.IsDirectory && item.Kind == CandidateKind.StaleUserTemporaryFile &&
        ReferenceEquals(item.Rule, ScanCatalog.Factory.General) && item.InspectionReason is null
            ? null
            : "Solo se admiten archivos .tmp antiguos detectados por la regla de fábrica.";

    public async Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission)
    {
        var result = await scanner.DeletePermanentManualAsync(plan, item,
            commit => { admission.TryCommit(commit); }, admission.CancellationToken).ConfigureAwait(false);
        if (!string.Equals(item.FullPath, result.Path, StringComparison.Ordinal))
            return Unverified();
        return Describe(result);
    }

    private static CleanupFileResult Describe(ManualPermanentResult result)
    {
        if (!Enum.IsDefined(result.Reason) || (result.Status == ManualPermanentStatus.Deleted) !=
            (result.Reason == ManualPermanentReason.None))
            return Unverified();

        var state = result.Status switch
        {
            ManualPermanentStatus.Deleted => CleanupFileState.Completed,
            ManualPermanentStatus.NotProcessed => CleanupFileState.NotProcessed,
            ManualPermanentStatus.Rejected when result.Reason is ManualPermanentReason.Contended or
                ManualPermanentReason.AccessDenied or ManualPermanentReason.Unavailable => CleanupFileState.Failed,
            ManualPermanentStatus.Rejected => CleanupFileState.Skipped,
            ManualPermanentStatus.Failed => CleanupFileState.Failed,
            _ => CleanupFileState.Uncertain
        };
        if (state == CleanupFileState.Uncertain || result.Reason == ManualPermanentReason.CompletionUnverified)
            return Unverified();

        var reason = result.Reason switch
        {
            ManualPermanentReason.None => "Se verificó que el archivo ya no está en la ruta original.",
            ManualPermanentReason.InvalidObservation => "El análisis ya no está vigente. Vuelva a analizar antes de seleccionar archivos.",
            ManualPermanentReason.Ineligible => "El archivo no cumple los requisitos del borrado manual. Revise las omisiones del análisis.",
            ManualPermanentReason.Cancelled => "Se detuvo el lote antes de iniciar el borrado de este archivo.",
            ManualPermanentReason.Busy => "Hay otra operación de borrado activa. Espere a que termine y vuelva a analizar.",
            ManualPermanentReason.Missing => "El archivo ya no está en la ruta analizada. Compruebe la ruta y vuelva a analizar.",
            ManualPermanentReason.Contended => "El archivo está en uso. Cierre normalmente la aplicación que lo usa y vuelva a analizar.",
            ManualPermanentReason.AccessDenied => "Acceso denegado. No se elevaron permisos; revise el acceso al archivo.",
            ManualPermanentReason.Protected => "El archivo está protegido. Déjelo sin cambios.",
            ManualPermanentReason.Changed => "El archivo cambió desde el análisis. Vuelva a analizar antes de volver a seleccionarlo.",
            ManualPermanentReason.PolicyChanged => "Las reglas o protecciones cambiaron. Revise las preferencias y vuelva a analizar.",
            ManualPermanentReason.PolicyUnavailable => "No se pudo verificar la configuración o las protecciones. Revise las preferencias y vuelva a analizar.",
            ManualPermanentReason.UnsupportedVolume => "El volumen no es compatible con el borrado manual. Solo se admiten volúmenes NTFS locales fijos.",
            ManualPermanentReason.Unavailable => "No se pudo acceder al archivo con seguridad. Compruebe su estado y vuelva a analizar.",
            ManualPermanentReason.NativeFailure => "Windows rechazó el borrado. Compruebe el estado del archivo antes de volver a analizar.",
            ManualPermanentReason.CommitRefused => "La confirmación ya no está vigente. Revise el alcance, la selección y las preferencias.",
            _ => "No se pudo verificar el motivo."
        };
        // A sharing violation can carry the scanner's coarse AccessDenied detail.
        // Prefer the more specific "in use" reason for that combination only.
        if (result.Detail is { } detail && result.Reason != ManualPermanentReason.Cancelled &&
            !(result.Reason == ManualPermanentReason.Contended && detail == SkipReason.AccessDenied))
            reason += $" Detalle: {InspectionText.For(detail)}.";
        return new(state, reason, result.StopsBatch);
    }

    private static CleanupFileResult Unverified() => new(CleanupFileState.Uncertain,
        "No se pudo verificar el borrado ni confirmar que el archivo siga en la ruta original. Compruebe esa ruta antes de volver a analizar.",
        StopBatch: true);
}

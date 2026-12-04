using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Cleanup;

internal sealed class RecycleCleanupOperation(WindowsScanner scanner) : IManualCleanupOperation
{
    public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => WindowsScanner.RecycleReviewRefusal(item) switch
    {
        null => null,
        SkipReason.AmbiguousPath => "Solo se admiten rutas normales de unidad local de hasta 259 caracteres.",
        _ => "Solo se admiten archivos .tmp antiguos detectados por la regla de fábrica."
    };

    public async Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission)
    {
        var result = await scanner.RecycleManualAsync(plan, item,
            commit => { admission.TryCommit(commit); }, admission.CancellationToken).ConfigureAwait(false);
        if (!string.Equals(item.FullPath, result.Path, StringComparison.Ordinal))
            return Unverified();

        return result.Status switch
        {
            ManualRecycleStatus.Recycled => new(CleanupFileState.Completed,
                "Windows confirmó que el archivo se movió a la Papelera.", result.StopsBatch),
            ManualRecycleStatus.RefusedOriginalVerified => new(CleanupFileState.Failed,
                WithShellDetail("Windows no pudo mover el archivo a la Papelera. Se verificó el original en su ruta.", result),
                result.StopsBatch),
            ManualRecycleStatus.CancelledOriginalVerified => new(CleanupFileState.NotProcessed,
                WithShellDetail("Se canceló el movimiento a la Papelera. Se verificó el original en su ruta.", result),
                StopBatch: true),
            ManualRecycleStatus.NotProcessed or ManualRecycleStatus.Rejected => DescribeRejection(result),
            _ => Unverified(result.ShellDetail)
        };
    }

    private static CleanupFileResult DescribeRejection(ManualRecycleResult result)
    {
        var state = result.Status == ManualRecycleStatus.NotProcessed ? CleanupFileState.NotProcessed :
            result.Reason is ManualPermanentReason.Contended or ManualPermanentReason.AccessDenied or
                ManualPermanentReason.Unavailable ? CleanupFileState.Failed : CleanupFileState.Skipped;
        var reason = result.Reason switch
        {
            ManualPermanentReason.InvalidObservation => "El análisis ya no está vigente. Vuelva a analizar antes de seleccionar archivos.",
            ManualPermanentReason.Ineligible => "El archivo o la ruta no cumplen los requisitos para mover a la Papelera.",
            ManualPermanentReason.Cancelled => "Se detuvo el lote antes de autorizar el movimiento de este archivo.",
            ManualPermanentReason.Busy => "Hay otra operación de Papelera activa. Espere a que termine y vuelva a analizar.",
            ManualPermanentReason.Missing => "El archivo ya no está en la ruta analizada. Compruebe la ruta y vuelva a analizar.",
            ManualPermanentReason.Contended => "El archivo está en uso. Cierre normalmente la aplicación que lo usa y vuelva a analizar.",
            ManualPermanentReason.AccessDenied => "Acceso denegado. No se elevaron permisos; revise el acceso al archivo.",
            ManualPermanentReason.Protected => "El archivo está protegido. Déjelo sin cambios.",
            ManualPermanentReason.Changed => "El archivo cambió desde el análisis. Vuelva a analizar antes de volver a seleccionarlo.",
            ManualPermanentReason.PolicyChanged => "Las reglas o protecciones cambiaron. Revise las preferencias y vuelva a analizar.",
            ManualPermanentReason.PolicyUnavailable => "No se pudo verificar la configuración o las protecciones. Revise las preferencias y vuelva a analizar.",
            ManualPermanentReason.UnsupportedVolume => "Solo se admiten volúmenes NTFS locales fijos para mover a la Papelera.",
            ManualPermanentReason.Unavailable => "No se pudo acceder al archivo con seguridad. Compruebe su estado y vuelva a analizar.",
            ManualPermanentReason.CommitRefused => "La confirmación ya no está vigente. Revise el alcance, la selección y las preferencias.",
            _ => null
        };
        if (reason is null)
            return Unverified();
        if (result.Detail is { } detail &&
            !(result.Reason == ManualPermanentReason.Contended && detail == SkipReason.AccessDenied))
            reason += $" Detalle: {InspectionText.For(detail)}.";
        return new(state, reason, result.StopsBatch);
    }

    private static string WithShellDetail(string reason, ManualRecycleResult result) =>
        string.IsNullOrWhiteSpace(result.ShellDetail) ? reason : $"{reason} Detalle de Windows: {result.ShellDetail}";

    private static CleanupFileResult Unverified(string? detail = null) => new(CleanupFileState.Uncertain,
        string.IsNullOrWhiteSpace(detail)
            ? "No se pudo confirmar el movimiento a la Papelera ni verificar el original. Compruebe la ruta original y la Papelera antes de volver a analizar."
            : $"No se pudo confirmar el movimiento a la Papelera ni verificar el original. Compruebe la ruta original y la Papelera antes de volver a analizar. Detalle de Windows: {detail}",
        StopBatch: true);
}

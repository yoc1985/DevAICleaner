using System.Collections.Immutable;

namespace DevAICleaner.Desktop.Cleanup;

internal sealed record CleanupOutcome(string FullPath, CleanupAction Action, CleanupFileResult Result)
{
    public string Status => Result.State switch
    {
        CleanupFileState.Completed => Action == CleanupAction.Recycle ? "Movido a la Papelera" : "Eliminado",
        CleanupFileState.Skipped => "Omitido",
        CleanupFileState.Failed => "Fallido",
        CleanupFileState.Uncertain => "Fallido · resultado indeterminado",
        _ => "No procesado"
    };

    public string Reason => Result.Reason;
    public string Detail => $"{FullPath}{Environment.NewLine}{Status}: {Reason}";
}

internal sealed record CleanupBatchReport(CleanupReview Review, ImmutableArray<CleanupOutcome> Entries)
{
    public string Summary => $"{Review.ActionText} · "
        + $"{Entries.Count(e => e.Result.State == CleanupFileState.Completed):N0} completados · "
        + $"{Entries.Count(e => e.Result.State == CleanupFileState.Skipped):N0} omitidos · "
        + $"{Entries.Count(e => e.Result.State is CleanupFileState.Failed or CleanupFileState.Uncertain):N0} fallidos · "
        + $"{Entries.Count(e => e.Result.State == CleanupFileState.NotProcessed):N0} no procesados.";

    public string Guidance => Entries.Any(e => e.Result.State == CleanupFileState.Uncertain)
        ? "Resultado indeterminado: compruebe el origen y, si corresponde, la Papelera antes de volver a analizar. No se reintentó."
        : Review.Action == CleanupAction.PermanentDelete
            ? "Vuelva a analizar antes de revisar el estado actual. No se puede deshacer un borrado permanente."
            : "Vuelva a analizar antes de revisar el estado actual. Compruebe los elementos movidos en la Papelera.";
}

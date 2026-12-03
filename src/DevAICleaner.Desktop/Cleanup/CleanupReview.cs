using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Cleanup;

internal enum CleanupAction { Recycle, PermanentDelete }

internal sealed record CleanupReviewEntry(CleanItem Original, bool Hidden, string? Refusal)
{
    public string FullPath => Original.FullPath;
    public string Availability => Refusal is null ? "Disponible para revisar" : "No disponible";
    public string Detail => $"{FullPath}{Environment.NewLine}{Availability}: "
        + (Refusal ?? "El archivo se volverá a comprobar antes de actuar.")
        + (Hidden ? $"{Environment.NewLine}Marcado y oculto por el filtro." : "");
}

internal sealed record CleanupReview(CleanupAction Action, ManualScanPlan Plan, CleanMode Mode,
    ImmutableArray<string> EffectiveRoots, ScanSettings SessionSettings, CatalogSnapshot Configuration,
    long ScanGeneration, ImmutableArray<CleanupReviewEntry> Entries)
{
    internal string ActionText => Action == CleanupAction.Recycle ? "Mover a la Papelera" : "Eliminar permanentemente";
    internal string Warning => Action == CleanupAction.PermanentDelete ? "No se puede deshacer" : "";
    internal string Summary => $"Inspección manual por carpetas · {Entries.Length:N0} archivos marcados "
        + $"({Entries.Count(entry => entry.Hidden):N0} ocultos por filtros; "
        + $"{Entries.Count(entry => entry.Refusal is null):N0} disponibles para revisar).";
}

internal sealed class CleanupReviewBinding(CleanupReview review) : DispatcherObject, INotifyPropertyChanged
{
    private bool presented;
    private bool invalidated;
    internal CleanupReview Review { get; } = review;
    public bool IsInvalidated { get { VerifyAccess(); return invalidated; } }
    public bool CanConfirm => !IsInvalidated && Review.Entries.Any(entry => entry.Refusal is null);
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Invalidate()
    {
        VerifyAccess();
        if (invalidated)
            return;
        invalidated = true;
        PropertyChanged?.Invoke(this, new(nameof(CanConfirm)));
        PropertyChanged?.Invoke(this, new(nameof(IsInvalidated)));
    }

    internal bool TryBeginPresentation()
    {
        if (IsInvalidated || presented)
            return false;
        presented = true;
        return true;
    }
}

using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DevAICleaner.Core;

namespace DevAICleaner.Desktop.Workflow;

// The UI sees scanner observations, not permission to act on a path. Keep the original U2
// object intact for the scanner's private snapshot/identity comparison.
internal sealed record InspectionObservation(string FullPath, string RuleId, string Category, RiskLevel Risk,
    CandidateKind Kind, FileIdentity Identity, long EstimatedBytes, DateTimeOffset LastWriteTimeUtc,
    SkipReason? InspectionReason, bool RecyclingAvailable)
{
    internal CleanItem? Original { get; init; }
    internal bool IsDirectory => Original?.IsDirectory == true;
    internal bool IsTechnicalCandidate =>
        !IsDirectory && Kind == CandidateKind.StaleUserTemporaryFile && RuleId == "user_temp_files" && InspectionReason is null;
}

internal sealed record InspectionResult(ScanStatus Status, ImmutableArray<InspectionObservation> Items,
    ImmutableDictionary<SkipReason, int> Omissions, ScanProgress Progress);

internal interface IInspectionScanner
{
    Task<InspectionResult> ScanAsync(ScanRequest request, CancellationToken token, IProgress<ScanProgress> progress);
    Task<ScanRevalidation> RevalidateAsync(ScanRequest request, InspectionObservation observation, CancellationToken token);
}

internal sealed class InspectionScanner(IReadOnlyScanner scanner) : IInspectionScanner
{
    public async Task<InspectionResult> ScanAsync(ScanRequest request, CancellationToken token,
        IProgress<ScanProgress> progress)
    {
        var result = await scanner.ScanAsync(request, token, progress).ConfigureAwait(false);
        return new(result.Status, result.Items.Select(Project).ToImmutableArray(), result.Omissions, result.Progress);
    }

    public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, InspectionObservation observation,
        CancellationToken token) => observation.Original is { } original
        ? scanner.RevalidateAsync(request, original, token)
        : Task.FromResult(new ScanRevalidation(false, SkipReason.SnapshotChanged));

    internal static InspectionObservation Project(CleanItem item) => new(item.FullPath, item.Rule.Id,
        item.Rule.Category, item.Rule.Risk, item.Kind, item.Identity, item.EstimatedBytes, item.LastWriteTimeUtc,
        item.InspectionReason, item.RecyclingAvailable) { Original = item };
}

internal interface IInspectionPathActions
{
    void Copy(string path);
    void OpenFolder(string folder);
}

internal sealed class InspectionRow(InspectionObservation observation, bool fromCompleteScan, bool inspectionOnlyScope = false) : ObservableObject
{
    private bool isMarked;
    internal InspectionObservation Observation { get; } = observation;
    internal bool CanMark => fromCompleteScan && !inspectionOnlyScope && Observation.IsTechnicalCandidate
        && Risk is RiskLevel.Low or RiskLevel.Medium;
    internal bool CanMarkInBulk => CanMark && Risk == RiskLevel.Low;

    public string Name => Path.GetFileName(FullPath);
    public string ItemType => Observation.IsDirectory ? "Carpeta · solo lectura" : "Archivo";
    public string FullPath => Observation.FullPath;
    public string RuleId => Observation.RuleId;
    public string Reason => Observation.InspectionReason is { } reason ? InspectionText.For(reason)
        : Observation.IsTechnicalCandidate ? "Archivo temporal de usuario; antigüedad comprobada."
        : "Solo para inspección; origen no verificado para este fin.";
    internal string CategoryKey => Observation.InspectionReason == SkipReason.CustomRuleInspection
        ? Observation.Category : InspectionText.CategoryKey(Observation.Category);
    public string Category => InspectionText.Category(CategoryKey);
    public RiskLevel Risk => Observation.Risk;
    public string RiskText => InspectionText.Risk(Risk);
    public long EstimatedBytes => Observation.EstimatedBytes;
    public DateTimeOffset LastWriteTimeUtc => Observation.LastWriteTimeUtc.ToUniversalTime();
    public string LastWriteText => $"{LastWriteTimeUtc:yyyy-MM-dd HH:mm} UTC";
    public string RecyclingText => "No disponible: no se ha verificado un traslado seguro." + ActionRestriction;
    public string PermanentDeleteText => "No disponible: no se ha verificado un borrado seguro." + ActionRestriction;
    private string ActionRestriction => Observation.InspectionReason is not null ? $" {Reason}."
        : !CanMark ? $" {EligibilityText}" : "";
    public string EligibilityText => !fromCompleteScan ? "Solo inspección: análisis no completo."
        : inspectionOnlyScope ? "Solo inspección: alcance por unidad."
        : !Observation.IsTechnicalCandidate ? "Solo inspección."
        : Risk == RiskLevel.Low ? "Se puede simular."
        : Risk == RiskLevel.Medium ? "Riesgo medio: marque individualmente."
        : "No se puede simular: riesgo alto o desconocido.";

    public bool IsMarked
    {
        get => isMarked;
        internal set
        {
            if (SetProperty(ref isMarked, value))
                OnPropertyChanged(nameof(MarkText));
        }
    }

    public string MarkText => IsMarked ? "Incluido" : "No incluido";
}

internal sealed record InspectionOption<T>(T Value, string Label);
internal sealed record ScanOmission(SkipReason Reason, int Count)
{
    public string Text => $"{InspectionText.For(Reason)}: {Count:N0}";
}

// A frozen, display-only report. Does not expose scanner handles, execution credentials, or
// anything that can be consumed as permission by a future recycle operation.
internal sealed record SimulationPreview(long ScanGeneration, int HiddenAtStart, bool FullyChecked,
    ImmutableArray<SimulationEntry> Entries)
{
    public int CurrentCount => Entries.Count(entry => entry.Exclusion is null);
    public int ExcludedCount => Entries.Length - CurrentCount;
    public long CurrentBytes => Entries.Where(entry => entry.Exclusion is null).Aggregate(0L,
        (sum, entry) => sum + Math.Min(Math.Max(0, entry.EstimatedBytes), long.MaxValue - sum));
    public string Summary => $"{Entries.Length:N0} en la selección congelada ({HiddenAtStart:N0} ocultos al iniciar) · "
        + $"{CurrentCount:N0} verificados · {ExcludedCount:N0} excluidos · {CurrentBytes:N0} bytes lógicos verificados."
        + (FullyChecked ? "" : " Revalidación incompleta.");
}

internal sealed record SimulationEntry(string Name, string FullPath, long EstimatedBytes, bool RecyclingAvailable,
    SkipReason? Exclusion, bool WasChecked)
{
    public string Outcome => Exclusion is { } reason
        ? $"{(WasChecked ? "Excluido" : "Sin comprobar")}: {InspectionText.For(reason)}"
        : "Coincide con la observación";
    public string RecyclingText => "No disponible: no se ha verificado un traslado seguro.";
    public string PermanentDeleteText => "No disponible: no se ha verificado un borrado seguro.";
    public string CheckedLogicalBytes => WasChecked && Exclusion is null ? $"{EstimatedBytes:N0}" : "—";
}

internal sealed record ManualSimulationPreview(bool FullyChecked, ImmutableArray<SimulationEntry> Entries)
{
    public string Summary => $"{Entries.Count(entry => entry.Exclusion is null):N0} coinciden · "
        + $"{Entries.Count(entry => entry.WasChecked && entry.Exclusion is not null):N0} excluidos · "
        + $"{Entries.Count(entry => !entry.WasChecked):N0} sin comprobar."
        + (FullyChecked ? "" : " Revalidación incompleta. No se reintentó automáticamente.");
}

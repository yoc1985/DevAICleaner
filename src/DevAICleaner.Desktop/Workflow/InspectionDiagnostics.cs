using System.Collections.Immutable;
using System.IO;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal enum InspectionFamily { Other, Custom, Dotnet, FactoryTemporary }

internal sealed record InspectionDiagnosticGroup(InspectionFamily Family, string? Folder,
    int FileCount, int DirectoryCount, long ObservedBytes)
{
    internal string Describe(ScanStatus status)
    {
        var family = Family switch
        {
            InspectionFamily.FactoryTemporary => "Temporales de la regla de fábrica",
            InspectionFamily.Dotnet => "Artefactos .NET obj observados",
            InspectionFamily.Custom => "Coincidencias de reglas personalizadas",
            _ => "Otros hallazgos de inspección"
        };
        var availability = Family != InspectionFamily.FactoryTemporary
            ? "Solo inspección; sin acción de limpieza."
            : status == ScanStatus.Complete
                ? "Solo inspección aquí. Cualquier limpieza requiere una nueva revisión de la carpeta, sin garantía de disponibilidad."
                : "Solo inspección. Este resultado parcial no habilita acciones de limpieza.";
        return $"{family} · {Folder ?? "Carpeta contenedora no identificada"}\n"
            + $"{FileCount:N0} archivos · {DirectoryCount:N0} carpetas observadas · {ObservedBytes:N0} bytes lógicos. {availability}";
    }
}

// Frozen, display-only data: no original scanner objects, commands, or cleanup eligibility.
internal sealed record InspectionProjectFolder(string FullPath, bool IsBuildOutput);

internal sealed record InspectionDiagnosis(CleanMode Mode, ManualScopeKind Scope, ScanStatus Status,
    ImmutableArray<ManualRootSelection> Roots, ImmutableArray<ScanOmission> Omissions,
    ImmutableArray<InspectionDiagnosticGroup> Groups, int FileCount, long ObservedBytes,
    ImmutableArray<InspectionProjectFolder> ProjectFolders, ImmutableArray<ScanOmission> BuildOmissions)
{
    public string Header => Scope == ManualScopeKind.Folders ? "Hallazgos por _carpeta" : "Diag_nóstico del análisis";
    public string Title => Scope == ManualScopeKind.Folders ? "Hallazgos por carpeta" : "Diagnóstico del análisis";
    public string HelpText => Scope == ManualScopeKind.Folders
        ? "Solo lectura. Un resultado .NET reconoce la estructura observada, no quién la generó ni si se puede borrar."
        : "Resumen en solo lectura del análisis sin filtros de la tabla.";

    internal ImmutableArray<string> NpmPaths { get; init; } = [];
    internal ImmutableArray<ScanOmission> NpmOmissions { get; init; } = [];

    public ImmutableArray<string> Lines
    {
        get
        {
            var mode = Mode == CleanMode.General
                ? "General: el alcance previsto se limita al temporal verificado del usuario actual."
                : "IA y desarrollo: no incluye un análisis adicional del modo General.";
            var scope = Scope switch
            {
                ManualScopeKind.Folders => "Carpetas",
                ManualScopeKind.Volumes => "Unidades",
                _ => "Toda la PC"
            };
            var status = Status == ScanStatus.Complete ? "Análisis completo" : "Análisis parcial (solo inspección)";
            return
            [
                $"{status} · {scope} · {mode}",
                $"Análisis sin filtros de la tabla: {FileCount:N0} archivos observados · {ObservedBytes:N0} bytes lógicos de archivos"
                    + (Scope == ManualScopeKind.Folders ? " (estimación). " : ". ")
                    + "No indican espacio recuperable. Las carpetas no aportan bytes.",
                .. Scope == ManualScopeKind.Folders
                    ? new[] { "Solo lectura: los grupos muestran la carpeta contenedora observada, no identifican un proyecto "
                        + "ni acreditan la procedencia. No marcan archivos ni habilitan acciones de limpieza." } : [],
                "Raíces previstas al revisar el alcance:",
                .. Roots.Select(root => root.Omission is { } omission
                    ? $"{root.Selection} — omitida: {InspectionText.For(omission)}"
                    : $"{root.Selection} — raíz prevista: {root.SearchPath}"),
                .. Status == ScanStatus.Partial
                    ? new[] { "Cobertura no confirmada: no se sabe qué raíces previstas se recorrieron por completo." } : [],
                Omissions.IsEmpty ? "Omisiones del análisis: ninguna registrada." : "Omisiones globales del análisis (no por grupo):",
                .. Omissions.Select(omission => omission.Text),
                .. BuildOmissions.IsEmpty ? [] : new[] { "Omisiones de la inspección de carpetas .NET bin (solo lectura):" },
                .. BuildOmissions.Select(omission => omission.Text),
                .. ProjectFolders.IsEmpty ? [] : new[] { "Carpetas .NET (solo lectura): se comprobó la estructura de cada carpeta "
                    + "mostrada. No se acredita quién la generó, no se recomienda borrarla y no se habilitan acciones. No se aplica un filtro de fecha." },
                .. ProjectFolders.Where(folder => !folder.IsBuildOutput)
                    .Select(folder => $"Carpeta .NET obj con estructura de restauración verificada · {folder.FullPath}"),
                .. ProjectFolders.Any(folder => folder.IsBuildOutput) ? new[] {
                    "Las salidas .NET bin se muestran solo para la carpeta exacta de destino, no para toda la carpeta bin." } : [],
                .. ProjectFolders.Where(folder => folder.IsBuildOutput)
                    .Select(folder => $"Carpeta .NET bin con estructura de compilación reconocida · {folder.FullPath}"),
                .. NpmOmissions.IsEmpty ? [] : new[] {
                    "Cobertura npm incompleta: parte del alcance no se pudo comprobar. No se descarta que haya más carpetas npm." },
                .. NpmOmissions.Select(omission => omission.Text),
                .. NpmPaths.Select(path => $"Carpeta npm con contenido verificado · {path} · Solo inspección; sin acción de limpieza."),
                .. Groups.IsEmpty && ProjectFolders.IsEmpty && NpmPaths.IsEmpty ? new[] { "No se registraron hallazgos en este análisis." }
                    : Groups.Select(group => group.Describe(Status))
            ];
        }
    }

    internal static InspectionDiagnosis FromObservations(CleanMode mode, ManualScopeKind scope, ScanStatus status,
        ImmutableArray<ManualRootSelection> roots, ImmutableArray<ScanOmission> omissions,
        ImmutableArray<InspectionObservation> observations, ImmutableArray<InspectionProjectFolder> projectFolders = default,
        ImmutableArray<ScanOmission> buildOmissions = default)
    {
        var groups = new Dictionary<(InspectionFamily, string?), InspectionDiagnosticGroup>(new LocationComparer());
        var seen = new HashSet<FileIdentity>();
        var fileCount = 0;
        var bytes = 0L;
        // Use a stable observed path for aliases before bucketing by family and lexical parent.
        // A directory observation never preempts a file or contributes file bytes.
        foreach (var (item, family) in observations.Select(item => (Item: item, Family: Classify(item)))
            .OrderBy(entry => entry.Item.IsDirectory)
            .ThenBy(entry => entry.Item.FullPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Item.FullPath, StringComparer.Ordinal)
            .ThenBy(entry => entry.Family)
            .ThenByDescending(entry => entry.Item.EstimatedBytes))
        {
            if (!seen.Add(item.Identity))
                continue;
            var folder = Path.GetDirectoryName(item.FullPath);
            var key = (family, folder);
            var group = groups.GetValueOrDefault(key) ?? new(family, folder, 0, 0, 0);
            if (item.IsDirectory)
            {
                groups[key] = group with { DirectoryCount = group.DirectoryCount + 1 };
                continue;
            }
            ++fileCount;
            bytes = AddBytes(bytes, item.EstimatedBytes);
            groups[key] = group with { FileCount = group.FileCount + 1, ObservedBytes = AddBytes(group.ObservedBytes, item.EstimatedBytes) };
        }

        var projectScope = mode == CleanMode.AiDev && scope == ManualScopeKind.Folders;
        return new(mode, scope, status, roots, omissions,
            [.. groups.Values.OrderByDescending(group => group.ObservedBytes).ThenBy(group => group.Family)
                .ThenBy(group => group.Folder, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.Folder, StringComparer.Ordinal)],
            fileCount, bytes, projectScope && !projectFolders.IsDefaultOrEmpty
                ? [.. projectFolders.OrderBy(folder => folder.FullPath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(folder => folder.FullPath, StringComparer.Ordinal)] : [],
            projectScope && !buildOmissions.IsDefaultOrEmpty ? buildOmissions : []);
    }

    private static long AddBytes(long sum, long bytes) => sum + Math.Min(Math.Max(0L, bytes), long.MaxValue - sum);

    private static InspectionFamily Classify(InspectionObservation item)
    {
        var original = item.Original;
        if (original is not null && (original.FullPath != item.FullPath || original.Identity != item.Identity ||
            original.Rule.Id != item.RuleId || original.Kind != item.Kind || original.InspectionReason != item.InspectionReason))
            return InspectionFamily.Other;

        return item switch
        {
            { Kind: CandidateKind.StaleUserTemporaryFile, RuleId: "user_temp_files", InspectionReason: null,
                Original: { IsDirectory: false } temp }
                when ReferenceEquals(temp.Rule, ScanCatalog.Factory.General) => InspectionFamily.FactoryTemporary,
            { Kind: CandidateKind.InspectionOnly, InspectionReason: SkipReason.CustomRuleInspection }
                when Guid.TryParseExact(item.RuleId, "D", out var id) && id != Guid.Empty && id.ToString("D") == item.RuleId
                => InspectionFamily.Custom,
            { Kind: CandidateKind.InspectionOnly, RuleId: "dotnet_obj", IsDirectory: false,
                InspectionReason: SkipReason.ArtifactProvenanceUnverified or SkipReason.GitUnverified }
                when original is null || ReferenceEquals(original.Rule, ScanCatalog.Factory.Development) => InspectionFamily.Dotnet,
            _ => InspectionFamily.Other
        };
    }

    private sealed class LocationComparer : IEqualityComparer<(InspectionFamily Family, string? Folder)>
    {
        public bool Equals((InspectionFamily Family, string? Folder) x, (InspectionFamily Family, string? Folder) y) =>
            x.Family == y.Family && StringComparer.OrdinalIgnoreCase.Equals(x.Folder, y.Folder);

        public int GetHashCode((InspectionFamily Family, string? Folder) key) =>
            HashCode.Combine(key.Family, key.Folder is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(key.Folder));
    }
}

using DevAICleaner.Core;

namespace DevAICleaner.Desktop.Workflow;

internal static class InspectionText
{
    internal static string CategoryKey(string category) => category is "dotnet" or "userTemp" ? category : "unknown";

    internal static string Category(string key) => key switch
    {
        "dotnet" => "Artefactos .NET",
        "userTemp" => "Temporales de usuario",
        "unknown" => "Categoría desconocida",
        _ => key
    };

    internal static string Risk(RiskLevel risk) => risk switch
    {
        RiskLevel.Low => "Bajo",
        RiskLevel.Medium => "Medio",
        RiskLevel.High => "Alto",
        _ => "Desconocido"
    };

    internal static string ResultsStatus(int visible, int total) => total == 0 ? ""
        : visible == 0 ? "Ningún resultado coincide con los filtros"
        : $"Resultados visibles: {visible:N0} de {total:N0}";

    internal static string For(SkipReason reason) => reason switch
    {
        SkipReason.InvalidRoot => "Raíz no válida",
        SkipReason.UnsupportedVolume => "Volumen no compatible",
        SkipReason.OutsideRuleScope => "Fuera del ámbito de la regla",
        SkipReason.ProtectedPath => "Ruta protegida",
        SkipReason.RuleDisabled => "Regla desactivada",
        SkipReason.SettingsUnavailable => "No se pudo verificar la configuración",
        SkipReason.CatalogUnavailable => "Catálogo no disponible",
        SkipReason.ProtectionUnavailable => "No se pudieron verificar las protecciones",
        SkipReason.DuplicateRoot => "Raíz duplicada",
        SkipReason.DuplicateObject => "Objeto duplicado",
        SkipReason.AmbiguousPath => "Ruta ambigua",
        SkipReason.ReparsePoint => "Enlace o punto de reanálisis",
        SkipReason.AccessDenied => "Acceso denegado",
        SkipReason.ObjectUnavailable => "Objeto no disponible",
        SkipReason.ObjectChanged => "El objeto cambió durante la lectura",
        SkipReason.UnsafeFile => "Archivo no verificado",
        SkipReason.UnsupportedTemporaryName => "Nombre no admitido por la regla de temporales",
        SkipReason.NotOldEnough => "Demasiado reciente",
        SkipReason.GitMetadata => "Metadatos de Git",
        SkipReason.GitUnverified => "Estado de Git no verificado",
        SkipReason.TrackedByGit => "Versionado por Git",
        SkipReason.NestedRepository => "Repositorio anidado",
        SkipReason.MissingProjectContext => "No se verificó el contexto del proyecto",
        SkipReason.UnclassifiedArtifact => "Artefacto sin clasificar",
        SkipReason.EntryLimit => "Límite de entradas",
        SkipReason.CandidateLimit => "Límite de resultados",
        SkipReason.ElapsedLimit => "Límite de tiempo",
        SkipReason.Cancelled => "Operación cancelada",
        SkipReason.SnapshotChanged => "La observación cambió; vuelva a analizar",
        SkipReason.IncompleteScan => "Análisis incompleto",
        SkipReason.TraversalCapacity => "Límite de recorrido",
        SkipReason.OplockUnavailable => "No se pudo asegurar una lectura estable",
        SkipReason.ArtifactProvenanceUnverified => "Procedencia del artefacto no verificada",
        SkipReason.CustomRuleInspection => "Coincidencia de una regla personalizada; solo inspección",
        SkipReason.ScanBusy => "El escáner sigue cerrando una lectura anterior; inténtelo más tarde",
        _ => "Motivo no disponible"
    };
}

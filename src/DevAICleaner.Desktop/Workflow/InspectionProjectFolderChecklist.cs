using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed class InspectionProjectFolderRow(string fullPath, DotnetCleanupFolderEvidence? finding, bool isNpm = false) : ObservableObject
{
    private bool isChecked = true;
    internal event Action? MarkChanged;

    public string FullPath { get; } = fullPath;
    public bool IsNpm { get; } = isNpm;
    public string? InspectionNotice => IsNpm
        ? "npm · Solo inspección. No se puede mover a la Papelera ni eliminar permanentemente." : null;
    internal DotnetCleanupFolderEvidence? Finding { get; } = isNpm ? null : finding;
    public bool IsChecked
    {
        get => isChecked;
        set
        {
            if (isChecked == value)
                return;
            isChecked = value;
            MarkChanged?.Invoke();
            OnPropertyChanged();
        }
    }
}

internal sealed record InspectionProjectFolderGroup(string ParentPath, ImmutableArray<InspectionProjectFolderRow> Folders);

internal sealed record InspectionProjectFolderPreview(ImmutableArray<string> Paths, string Guidance)
{
    public string PathsText => string.Join('\n', Paths);
    internal ImmutableArray<DotnetCleanupFolderEvidence> Findings { get; init; } = [];
}

internal sealed partial class InspectionViewModel
{
    private ImmutableArray<InspectionProjectFolderRow> projectFolderRows = [];
    private InspectionProjectFolderPreview? projectFolderPreview;
    public ImmutableArray<InspectionProjectFolderGroup> ProjectFolderGroups { get; private set; } = [];
    public InspectionProjectFolderPreview? ProjectFolderPreview => projectFolderPreview;
    public RelayCommand ReviewMarkedProjectFoldersCommand { get; }

    private void SetProjectFolders(ImmutableArray<DotnetCleanupFolderEvidence> findings,
        ImmutableArray<ProjectFolderObservation> observations = default)
    {
        if (projectFolderRows.IsEmpty && findings.IsEmpty && observations.IsDefaultOrEmpty)
            return;

        var exactPaths = findings.ToLookup(finding => finding.FullPath, StringComparer.Ordinal);
        var paths = exactPaths.Select(entry => entry.Key);
        if (!observations.IsDefaultOrEmpty)
        {
            // Whole bin is one target, including its subfolders. Covered build observations
            // stay in Diagnostics, not as independently uncheckable overlapping targets.
            paths = paths.Concat(observations.Select(observation => observation.FullPath).Where(path =>
                !findings.Any(finding => path.StartsWith(finding.FullPath + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))));
        }

        projectFolderGeneration = generation;
        SetProjectFolderRows(paths.Select(path => new InspectionProjectFolderRow(path,
            exactPaths[path].Take(2).ToArray() is [var finding] ? finding : null)));
    }

    private void SetNpmProjectFolders(ImmutableArray<string> paths)
    {
        if (paths.IsEmpty && !projectFolderRows.Any(row => row.IsNpm))
            return;

        // The scoped report can only add or retire its own inspection rows.
        // Keep the existing .NET row objects and their marks.
        if (!paths.IsEmpty)
            projectFolderGeneration = generation;
        var rows = projectFolderRows.Where(row => !row.IsNpm);
        SetProjectFolderRows(paths.Select(path => new InspectionProjectFolderRow(path, null, isNpm: true)).Concat(rows));
    }

    private void SetProjectFolderRows(IEnumerable<InspectionProjectFolderRow> rows)
    {
        foreach (var row in projectFolderRows)
            row.MarkChanged -= InvalidateProjectFolderPreview;
        projectFolderRows = [.. rows.DistinctBy(row => row.FullPath, StringComparer.Ordinal)
            .OrderBy(row => row.FullPath, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.FullPath, StringComparer.Ordinal)];
        foreach (var row in projectFolderRows)
            row.MarkChanged += InvalidateProjectFolderPreview;
        ProjectFolderGroups = [.. projectFolderRows.GroupBy(row => Path.GetDirectoryName(row.FullPath)!)
            .Select(group => new InspectionProjectFolderGroup(group.Key, [.. group]))];
        var hadPreview = projectFolderPreview is not null;
        projectFolderPreview = null;
        InvalidateProjectFolderSimulation();
        OnPropertyChanged(nameof(ProjectFolderGroups));
        OnPropertyChanged(nameof(HasProjectFolderPanel));
        if (hadPreview)
            OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private bool OwnsProjectFolderChecklist() => !disposed && projectFolderViewAttached &&
        completePlan is not null && !cancelRequested && !npmChecklistPending && projectFolderGeneration == generation &&
        !publishingProjectFolders.IsCancellationRequested && Mode == CleanMode.AiDev && IsFolderScope && savedScope is null;

    private bool CanReviewMarkedProjectFolders() => OwnsProjectFolderChecklist() && !IsScanning &&
        ActiveProjectFolder is null && projectFolderRows.Any(row => row.IsChecked);

    private void ReviewMarkedProjectFolders()
    {
        if (!CanReviewMarkedProjectFolders())
            return;
        var marked = projectFolderRows.Where(row => row.IsChecked).ToImmutableArray();
        if (TryReviewNpmProjectFolders(marked))
            return;

        var unavailable = marked.Where(row => row.Finding is null || projectFolderRows.Any(other =>
            !ReferenceEquals(row, other) && PathsOverlap(row.FullPath, other.FullPath))).ToArray();
        var findings = unavailable.Length == 0 && projectFolderServices is not null && presentProjectFolder is not null
            // Bin's existing checks read restore evidence in obj. Keep it until bin has settled.
            ? marked.Select(row => row.Finding!).OrderBy(finding => finding.Kind != DotnetCleanupFolderKind.Bin).ToImmutableArray()
            : [];
        var guidance = Roots.Length > 1 && marked.Length > 1
            ? "No se pueden ejecutar acciones sobre varias carpetas con varias raíces de análisis. Analice un solo proyecto."
            : unavailable.Length != 0
                ? "No se actuará sobre ninguna carpeta de esta selección. Desmarque las rutas no disponibles o superpuestas y vuelva a revisar:\n" +
                    string.Join('\n', unavailable.Select(row => row.FullPath)) + "\n"
                : findings.IsEmpty
                    ? "La eliminación permanente no está disponible para esta selección."
                    : findings.Length == 1
                        ? "Puede solicitar la revisión para eliminar esta carpeta completa de forma permanente."
                        : "Se verificarán todas las rutas antes de actuar. Para eliminar permanentemente, cada carpeta requiere su propia confirmación. " +
                            "Si una no se confirma o no se completa, se detendrá la solicitud.";
        var recycleGuidance = projectFolderServices?.Review.CanRecycle != true || findings.IsEmpty
            ? "Mover a la Papelera no está disponible para esta selección."
            : findings.Length == 1
                ? "También puede solicitar una revisión para mover esta carpeta completa a la Papelera."
                : Roots.Length == 1
                    ? "Se verifican todas las carpetas antes del primer traslado a la Papelera."
                    : "Para mover varias carpetas a la Papelera, analice un solo proyecto.";
        projectFolderPreview = new([.. marked.Select(row => row.FullPath)],
            guidance + "\n" + recycleGuidance) { Findings = findings };
        OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private bool TryReviewNpmProjectFolders(ImmutableArray<InspectionProjectFolderRow> marked)
    {
        var npmPaths = marked.Where(row => row.IsNpm).Select(row => row.FullPath).ToImmutableArray();
        if (npmPaths.IsEmpty)
            return false;

        var guidance = "No se actuará sobre ninguna carpeta marcada. " +
            "Mover a la Papelera y eliminar permanentemente no están disponibles para esta selección.\n" +
            "Rutas npm de solo inspección:\n" + string.Join('\n', npmPaths);
        if (npmPaths.Length < marked.Length)
            guidance += "\nPara revisar una acción sobre otras carpetas, desmarque las rutas npm y vuelva a revisar.";
        projectFolderPreview = new([.. marked.Select(row => row.FullPath)], guidance);
        OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
        return true;
    }

    private static bool PathsOverlap(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void InvalidateProjectFolderPreview()
    {
        var hadPreview = projectFolderPreview is not null;
        projectFolderPreview = null;
        InvalidateProjectFolderSimulation();
        RevokeProjectFolderAction();
        if (hadPreview)
            OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private void NotifyProjectFolderCommands()
    {
        ReviewMarkedProjectFoldersCommand.NotifyCanExecuteChanged();
        NotifyProjectFolderActionCommands();
        NotifyProjectFolderSimulationCommands();
    }

    private void NotifyProjectFolderActionCommands()
    {
        ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
        ReviewProjectFolderRecycleCommand.NotifyCanExecuteChanged();
    }
}

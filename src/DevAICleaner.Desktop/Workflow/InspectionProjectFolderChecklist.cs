using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed class InspectionProjectFolderRow(string fullPath, DotnetCleanupFolderEvidence? finding) : ObservableObject
{
    private bool isChecked = true;
    internal event Action? MarkChanged;

    public string FullPath { get; } = fullPath;
    internal DotnetCleanupFolderEvidence? Finding { get; } = finding;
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

        foreach (var row in projectFolderRows)
            row.MarkChanged -= InvalidateProjectFolderPreview;
        projectFolderGeneration = generation;
        projectFolderRows = [.. paths.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal)
            .Select(path => new InspectionProjectFolderRow(path,
                exactPaths[path].Take(2).ToArray() is [var finding] ? finding : null))];
        foreach (var row in projectFolderRows)
            row.MarkChanged += InvalidateProjectFolderPreview;
        ProjectFolderGroups = [.. projectFolderRows.GroupBy(row => Path.GetDirectoryName(row.FullPath)!)
            .Select(group => new InspectionProjectFolderGroup(group.Key, [.. group]))];
        var hadPreview = projectFolderPreview is not null;
        projectFolderPreview = null;
        OnPropertyChanged(nameof(ProjectFolderGroups));
        OnPropertyChanged(nameof(HasProjectFolderPanel));
        if (hadPreview)
            OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private bool OwnsProjectFolderChecklist() => !disposed && projectFolderViewAttached &&
        completePlan is not null && !cancelRequested && projectFolderGeneration == generation &&
        !publishingProjectFolders.IsCancellationRequested && Mode == CleanMode.AiDev && IsFolderScope && savedScope is null;

    private bool CanReviewMarkedProjectFolders() => OwnsProjectFolderChecklist() && !IsScanning &&
        ActiveProjectFolder is null && projectFolderRows.Any(row => row.IsChecked);

    private void ReviewMarkedProjectFolders()
    {
        if (!CanReviewMarkedProjectFolders())
            return;
        var marked = projectFolderRows.Where(row => row.IsChecked).ToImmutableArray();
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
                        : "Se verificarán todas las rutas antes de actuar. Cada carpeta requiere su propia confirmación. " +
                            "Si una no se confirma o no se completa, se detendrá la solicitud.";
        var recycleGuidance = projectFolderServices?.Review.CanRecycle != true || findings.IsEmpty
            ? "Mover a la Papelera no está disponible para esta selección."
            : findings.Length == 1
                ? "También puede solicitar una revisión para mover esta carpeta completa a la Papelera."
                : "Para mover a la Papelera, deje marcada una sola carpeta y vuelva a revisar.";
        projectFolderPreview = new([.. marked.Select(row => row.FullPath)],
            guidance + "\n" + recycleGuidance) { Findings = findings };
        OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private static bool PathsOverlap(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void InvalidateProjectFolderPreview()
    {
        var hadPreview = projectFolderPreview is not null;
        projectFolderPreview = null;
        RevokeProjectFolderAction();
        if (hadPreview)
            OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

    private void NotifyProjectFolderCommands()
    {
        ReviewMarkedProjectFoldersCommand.NotifyCanExecuteChanged();
        NotifyProjectFolderActionCommands();
    }

    private void NotifyProjectFolderActionCommands()
    {
        ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
        ReviewProjectFolderRecycleCommand.NotifyCanExecuteChanged();
    }
}

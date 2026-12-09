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
    internal DotnetCleanupFolderEvidence? PermanentFinding { get; init; }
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
        var finding = marked.Length == 1 && projectFolderServices is not null && presentProjectFolder is not null
            ? marked[0].Finding : null;
        var guidance = marked.Length > 1
            ? "No se pueden ejecutar acciones sobre varias carpetas. Esta selección solo se puede revisar."
            : finding is null
                ? "No hay una acción de eliminación permanente disponible para esta carpeta."
                : "Puede solicitar la revisión para eliminar esta carpeta completa de forma permanente.";
        projectFolderPreview = new([.. marked.Select(row => row.FullPath)],
            guidance + " Mover carpetas a la papelera no está disponible.") { PermanentFinding = finding };
        OnPropertyChanged(nameof(ProjectFolderPreview));
        NotifyProjectFolderCommands();
    }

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
        ReviewProjectFolderPermanentCommand.NotifyCanExecuteChanged();
    }
}

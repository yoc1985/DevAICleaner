using System.Collections.Immutable;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private sealed record FolderReviewOffer(InspectionDiagnosis Diagnosis, long Generation,
        CatalogSnapshot? Preferences, CancellationToken ScanToken, ImmutableArray<InspectionDiagnosticGroup> Groups);

    private FolderReviewOffer? folderReviewOffer;
    private InspectionDiagnosticGroup? selectedDiagnosticGroup;
    private long diagnosticPickerRevision;
    private long settledDiagnosisGeneration;
    private bool checkingDiagnosticFolder;

    public AsyncRelayCommand ReviewFolderCommand { get; }
    public ImmutableArray<InspectionDiagnosticGroup> DiagnosticFolders => folderReviewOffer?.Groups ?? [];
    public bool HasDiagnosticFolders => !DiagnosticFolders.IsEmpty;

    public InspectionDiagnosticGroup? SelectedDiagnosticGroup
    {
        get => selectedDiagnosticGroup;
        set
        {
            var next = value is not null && CurrentFolderReview() is { } offer &&
                offer.Groups.Any(group => ReferenceEquals(group, value)) ? value : null;
            if (ReferenceEquals(next, selectedDiagnosticGroup))
                return;
            selectedDiagnosticGroup = next;
            ++diagnosticPickerRevision;
            OnPropertyChanged();
            ReviewFolderCommand.NotifyCanExecuteChanged();
        }
    }

    private FolderReviewOffer? CurrentFolderReview() =>
        !disposed && PreferencesReady && Mode == CleanMode.General && !IsFolderScope &&
        folderReviewOffer is { } offer && ReferenceEquals(offer.Diagnosis, Diagnostics) &&
        offer.Generation == generation && offer.Diagnosis.Scope == ScopeKind &&
        ReferenceEquals(offer.Preferences, preferences?.Snapshot) ? offer : null;

    private bool CanReviewFolder() => !checkingDiagnosticFolder && CanStageDiagnosticFolder();

    private bool FolderReviewIdle => !IsScanning && !preparing && !CopyFocusedCommand.IsRunning &&
        folderRun is null && simulationRun is null && cleanupRun is null;

    private bool CanStageDiagnosticFolder() => FolderReviewIdle && !cancelRequested &&
        CurrentFolderReview() is { } offer && offer.Generation == settledDiagnosisGeneration &&
        !offer.ScanToken.IsCancellationRequested && selectedDiagnosticGroup is not null;

    private async Task ReviewDiagnosticFolderAsync(CancellationToken token)
    {
        if (!CanReviewFolder() || folderReviewOffer is not { } offer ||
            selectedDiagnosticGroup?.Folder is not { } folder)
            return;

        var selection = diagnosticPickerRevision;
        checkingDiagnosticFolder = true;
        try
        {
            if (!await CheckPreferencesAsync(token) || token.IsCancellationRequested ||
                !CanStageDiagnosticFolder() || !ReferenceEquals(offer, folderReviewOffer) ||
                selection != diagnosticPickerRevision)
                return;

            // Invalidation can notify code that edits the scope or clears the picker
            // before the offer is retired. Neither edit may be overwritten here.
            if (!ResetScope("Revise el alcance antes de analizar.") ||
                selection != diagnosticPickerRevision ||
                token.IsCancellationRequested || offer.ScanToken.IsCancellationRequested ||
                !FolderReviewIdle || !PreferencesReady ||
                !ReferenceEquals(offer.Preferences, preferences?.Snapshot))
                return;

            SetScopeSelection(ManualScopeKind.Folders, [folder]);
            NotifyScopeSelection();
            NotifyEffectiveScope();
        }
        finally
        {
            checkingDiagnosticFolder = false;
            ReviewFolderCommand.NotifyCanExecuteChanged();
        }
    }

    private void SetFolderReviewOffer(InspectionDiagnosis? diagnosis, long current, CancellationToken scanToken = default)
    {
        // The offer belongs to the scan generation. Its own retirement clears the
        // selection before notifying bindings and is not an edit from the picker.
        selectedDiagnosticGroup = null;
        folderReviewOffer = diagnosis is { Mode: CleanMode.General, Status: ScanStatus.Complete or ScanStatus.Partial,
            Scope: ManualScopeKind.Volumes or ManualScopeKind.WholeComputer }
            ? new(diagnosis, current, preferences?.Snapshot, scanToken, [.. diagnosis.Groups.Where(IsReviewableFolderGroup)])
            : null;
    }

    private void NotifyFolderReview(long current)
    {
        if (current == generation)
            OnPropertyChanged(nameof(DiagnosticFolders));
        if (current == generation)
            OnPropertyChanged(nameof(HasDiagnosticFolders));
        if (current == generation)
            OnPropertyChanged(nameof(SelectedDiagnosticGroup));
        if (current == generation)
            ReviewFolderCommand.NotifyCanExecuteChanged();
    }

    // Validate the observed lexical parent with the ordinary picker syntax, without
    // normalizing it to a different path or making any claim about current access.
    internal static bool IsReviewableFolderGroup(InspectionDiagnosticGroup group)
    {
        if (group is not { Family: InspectionFamily.FactoryTemporary, FileCount: > 0, Folder: { } path })
            return false;
        try { return string.Equals(path, ValidatePath(path, allowVolume: false), StringComparison.OrdinalIgnoreCase); }
        catch (JsonException) { return false; }
    }
}

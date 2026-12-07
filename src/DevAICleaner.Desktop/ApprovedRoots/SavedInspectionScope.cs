using DevAICleaner.Core;
using DevAICleaner.Windows.ApprovedRoots;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private sealed record SavedScope(ApprovedRootRegistry Registry, ApprovedRootSelection Selection)
    {
        internal bool ManualSelectionRetired { get; set; }
    }

    private SavedScope? savedScope;
    internal ApprovedRootSelection? SavedSelection => savedScope?.Selection;
    internal long ScopeRevision => generation;
    internal bool SavedRootPreferencesReady => !disposed && PreferencesReady;
    internal bool CanStageSavedRoot => SavedRootPreferencesReady && CanChooseScope && FolderReviewIdle;

    internal Task<bool> CheckSavedRootPreferencesAsync(CancellationToken token) => CheckPreferencesAsync(token);

    internal bool StageSavedRoot(ApprovedRootRegistry registry, ApprovedRootSelection selection, long revision,
        Func<bool> ownsRequest)
    {
        if (generation != revision || !CanStageSavedRoot || !ownsRequest() ||
            !ResetScope(status: null) ||
            !CanStageSavedRoot || !ownsRequest())
            return false;

        var modeChanged = mode != CleanMode.AiDev;
        mode = CleanMode.AiDev;
        SetScopeSelection(ManualScopeKind.Folders, [selection.Path]);
        var source = savedScope = new(registry, selection);
        try
        {
            if (modeChanged)
                OnPropertyChanged(nameof(Mode));
            if (!ContinueHandoff())
                return false;
            NotifyScopeSelection();
            if (!ContinueHandoff())
                return false;
            NotifyEffectiveScope();
            if (!ContinueHandoff())
                return false;
            StatusText = "Carpeta aprobada seleccionada. Revise el alcance antes de analizar.";
            return ContinueHandoff();
        }
        catch
        {
            RetireSavedScope(source);
            throw;
        }

        bool ContinueHandoff()
        {
            // Synchronous notifications can retire the picker or change its row. Roll
            // back only this publication, never an independent scope installed by a callback.
            if (ownsRequest() && ReferenceEquals(savedScope, source) && generation == revision + 1)
                return true;
            RetireSavedScope(source);
            return false;
        }
    }

    internal void RevokeSavedRoot(ApprovedRootRow row)
    {
        if (savedScope is { } source && source.Selection.IsFor(row))
            RetireSavedScope(source);
    }

    internal void RetireManualSelectionForRevocation(ApprovedRootRow row)
    {
        if (savedScope is not { } source || !source.Selection.IsFor(row))
            return;
        // Even a failed edit must not revive this staged source's selector. The
        // ordinary inspection survives unless DG3 would independently retire it.
        source.ManualSelectionRetired = true;
        InvalidateManualFiles();
    }

    internal void ApplySavedRootRefresh(ApprovedRootSelection? requested, ApprovedRootSnapshot? current)
    {
        if (savedScope is { } source && ReferenceEquals(requested, source.Selection) &&
            !source.Selection.IsVerifiedIn(current))
            RetireSavedScope(source);
    }

    internal void RetireDetachedSavedRoot()
    {
        if (savedScope is { } source)
            RetireSavedScope(source);
    }

    private async Task<bool> CheckSavedScopeAsync(long current, CancellationToken token)
    {
        if (current != generation || disposed || token.IsCancellationRequested)
            return false;
        if (savedScope is not { } source)
            return true;

        var session = sessionSettings;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        bool verified;
        try
        {
            verified = await Task.Run(() => source.Registry.Verify(source.Selection, session, budget.Token), budget.Token)
                .WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception) { verified = false; }
        if (current != generation || disposed || token.IsCancellationRequested || !ReferenceEquals(savedScope, source))
            return false;
        if (!verified)
            RetireSavedScope(source);
        return verified;
    }

    private void RetireSavedScope(SavedScope source)
    {
        if (disposed || !ReferenceEquals(savedScope, source))
            return;
        SetScopeSelection(ManualScopeKind.Folders, []);
        if (ResetScope("Carpeta aprobada retirada o no verificable. Los resultados y la selección se descartaron."))
            NotifyScopeSelection();
    }
}

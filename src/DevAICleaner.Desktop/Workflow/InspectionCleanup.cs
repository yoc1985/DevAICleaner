using System.Collections.Immutable;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Desktop.Cleanup;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private const string InvalidContext = "Cambió la selección, el alcance o la configuración. Vuelva a analizar si corresponde.";
    private const string UncertainOutcome = "No se pudo confirmar el resultado. No se sabe si el archivo sigue en su ubicación original.";
    private readonly Dispatcher? cleanupDispatcher;
    private readonly Func<CleanupReviewBinding, bool>? presentCleanup;
    private CleanupRun? cleanupRun;
    private long? cleanupBlockedGeneration;
    private long cleanupSelectionRevision;
    private CleanupBatchReport? lastCleanup;

    public AsyncRelayCommand? RecycleCommand { get; }
    public AsyncRelayCommand? PermanentDeleteCommand { get; }
    public RelayCommand StopCleanupCommand { get; }
    public bool CanReviewRecycle => RecycleCommand is not null;
    public bool CanReviewPermanentDelete => PermanentDeleteCommand is not null;
    public bool IsExecutingCleanup => cleanupRun?.Executing == true;
    public bool CanStopCleanup => IsExecutingCleanup && cleanupRun!.StopReason is null;
    public string CleanupProgressText => CanStopCleanup
        ? "Procesando archivos de la selección confirmada…"
        : "Deteniendo el lote. Se espera el resultado de la operación en curso.";
    public CleanupBatchReport? LastCleanup => lastCleanup;
    public bool HasCleanupReport => lastCleanup is not null;

    private bool CanReviewCleanup() => cleanupDispatcher?.CheckAccess() == true && !disposed && IsFolderScope &&
        !IsScanning && !preparing && preferences?.Snapshot is not null && completePlan is not null &&
        marks.Count != 0 && marks.All(row => row.Observation.Original is not null) &&
        cleanupRun is null && cleanupBlockedGeneration != generation &&
        simulationRun is null && folderRun is null;

    private async Task RunCleanupAsync(CleanupAction action, IManualCleanupOperation operation)
    {
        if (!CanReviewCleanup())
            return;

        var source = preferences!;
        var plan = completePlan!;
        var marked = ActionRows;
        var selection = cleanupSelectionRevision;
        var review = new CleanupReview(action, plan, Mode,
            [.. prepared!.Roots.Where(root => root.Omission is null && root.SearchPath is not null)
                .Select(root => root.SearchPath!)],
            sessionSettings, source.Snapshot!, generation,
            [.. marked.Select(row => new CleanupReviewEntry(row.Observation.Original!, !visible.Contains(row),
                GetReviewRefusal(row)))]);
        var run = cleanupRun = new CleanupRun(new CleanupReviewBinding(review));
        NotifyCleanupState();
        try
        {
            if (!await CheckCurrentAsync())
                return;
            bool confirmed;
            try { confirmed = presentCleanup!(run.Binding); }
            catch (Exception) { return; } // Presentation failure cannot confer consent.
            if (!confirmed || !run.Binding.CanConfirm || !IsCurrent())
                return;

            run.Executing = true;
            NotifyCleanupState();
            var outcomes = ImmutableArray.CreateBuilder<CleanupOutcome>(review.Entries.Length);
            for (var index = 0; index < review.Entries.Length; index++)
            {
                var entry = review.Entries[index];
                CleanupFileResult result;
                if (!await CheckCurrentAsync())
                    result = new(CleanupFileState.NotProcessed, run.StopReason ?? InvalidContext);
                else if (entry.Refusal is { } refusal)
                    result = new(CleanupFileState.Skipped, refusal);
                else
                    result = await ExecuteFileAsync(entry);

                outcomes.Add(new(entry.FullPath, action, result));
                if ((result.State == CleanupFileState.Uncertain || result.StopBatch) && generation == review.ScanGeneration)
                    cleanupBlockedGeneration = generation;
                if (result.State == CleanupFileState.Uncertain || result.StopBatch)
                    run.Stop($"Lote detenido: {result.Reason}");
            }

            var entries = outcomes.MoveToImmutable();
            if (generation == review.ScanGeneration && ReferenceEquals(completePlan, plan))
                RemoveCompletedRows(marked, entries);
            lastCleanup = new(review, entries);
            OnPropertyChanged(nameof(HasCleanupReport));
            OnPropertyChanged(nameof(LastCleanup));
        }
        finally
        {
            run.Binding.Invalidate();
            cleanupRun = null;
            NotifyCleanupState();
        }

        string? GetReviewRefusal(InspectionRow row)
        {
            try
            {
                var refusal = operation.ReviewRefusal(plan, row.Observation.Original!);
                return refusal is not null && string.IsNullOrWhiteSpace(refusal)
                    ? "No se pudo comprobar la disponibilidad de esta acción." : refusal;
            }
            catch (Exception) { return "No se pudo comprobar la disponibilidad de esta acción."; }
        }

        bool IsCurrent()
        {
            cleanupDispatcher!.VerifyAccess();
            return !disposed && ReferenceEquals(cleanupRun, run) && run.StopReason is null &&
                IsFolderScope && generation == review.ScanGeneration && ReferenceEquals(completePlan, plan) &&
                selection == cleanupSelectionRevision &&
                ReferenceEquals(preferences, source) && ReferenceEquals(source.Snapshot, review.Configuration) &&
                ReferenceEquals(sessionSettings, review.SessionSettings);
        }

        async Task<bool> CheckCurrentAsync()
        {
            if (IsCurrent() && await CheckPreferencesAsync(CancellationToken.None) && IsCurrent())
                return true;
            run.Stop(InvalidContext);
            return false;
        }

        async Task<CleanupFileResult> ExecuteFileAsync(CleanupReviewEntry entry)
        {
            var open = true;
            var requested = false;
            Task<CleanupFileResult>? settlement = null;
            var admission = new CleanupItemAdmission(beginCommit =>
                cleanupDispatcher!.InvokeAsync(() => CommitOnDispatcherAsync(beginCommit), DispatcherPriority.Background)
                    .Task.Unwrap());
            CleanupFileResult reported;
            try
            {
                // Intentionally no WaitAsync/timeout: never free the batch slot while this
                // operation can still finish, including when a stop is requested.
                reported = await operation.ExecuteAsync(plan, entry.Original, admission);
            }
            catch (Exception)
            {
                reported = new(CleanupFileState.Uncertain, UncertainOutcome);
            }
            finally { open = false; }

            if (settlement is not null)
            {
                try
                {
                    if (reported != await settlement || reported.State == CleanupFileState.NotProcessed)
                        return new(CleanupFileState.Uncertain, UncertainOutcome);
                }
                catch (Exception) { return new(CleanupFileState.Uncertain, UncertainOutcome); }
            }
            else if (reported.State == CleanupFileState.Completed)
                return new(CleanupFileState.Uncertain, UncertainOutcome);

            return Enum.IsDefined(reported.State) && !string.IsNullOrWhiteSpace(reported.Reason)
                ? reported : new(CleanupFileState.Uncertain, UncertainOutcome);

            async Task<CleanupFileResult> CommitOnDispatcherAsync(Func<Task<CleanupFileResult>> beginCommit)
            {
                cleanupDispatcher!.VerifyAccess();
                if (!open || requested)
                    return new(CleanupFileState.NotProcessed, "La autorización de este archivo ya no está disponible.");
                requested = true;
                if (!await CheckCurrentAsync() || !open)
                    return new(CleanupFileState.NotProcessed, run.StopReason ?? InvalidContext);
                var completion = new TaskCompletionSource<CleanupFileResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                settlement = completion.Task;
                CleanupFileResult actual;
                try { actual = await beginCommit(); }
                catch (Exception) { actual = new(CleanupFileState.Uncertain, UncertainOutcome); }
                completion.SetResult(actual);
                return actual;
            }
        }
    }

    private void RemoveCompletedRows(ImmutableArray<InspectionRow> marked, ImmutableArray<CleanupOutcome> entries)
    {
        var removed = new HashSet<InspectionRow>();
        for (var index = 0; index < entries.Length; index++)
            if (entries[index].Result.State == CleanupFileState.Completed)
                removed.Add(marked[index]);
        if (removed.Count == 0)
            return;
        InvalidateSimulation();
        rows = [.. rows.Where(row => !removed.Contains(row))];
        foreach (var row in removed)
        {
            marks.Remove(row);
            row.IsMarked = false;
        }
        OnPropertyChanged(nameof(CategoryChoices));
        RefreshFilters();
    }

    internal void InvalidateCleanup()
    {
        cleanupDispatcher?.VerifyAccess();
        ++cleanupSelectionRevision;
        if (cleanupRun?.Stop(InvalidContext) == true)
            NotifyCleanupProgress();
    }

    private void StopCleanup()
    {
        cleanupDispatcher?.VerifyAccess();
        if (CanStopCleanup && cleanupRun!.Stop("El usuario detuvo el lote."))
            NotifyCleanupProgress();
    }

    private void NotifyCleanupCommands()
    {
        RecycleCommand?.NotifyCanExecuteChanged();
        PermanentDeleteCommand?.NotifyCanExecuteChanged();
    }

    private void NotifyCleanupProgress()
    {
        OnPropertyChanged(nameof(IsExecutingCleanup));
        OnPropertyChanged(nameof(CanStopCleanup));
        OnPropertyChanged(nameof(CleanupProgressText));
        StopCleanupCommand.NotifyCanExecuteChanged();
    }

    private void NotifyCleanupState()
    {
        NotifyCleanupProgress();
        NotifyCleanupCommands();
        AnalyzeCommand.NotifyCanExecuteChanged();
        PrepareScopeCommand.NotifyCanExecuteChanged();
        SimulateCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
    }

    private sealed class CleanupRun(CleanupReviewBinding binding)
    {
        internal CleanupReviewBinding Binding { get; } = binding;
        internal bool Executing { get; set; }
        internal string? StopReason { get; private set; }

        internal bool Stop(string reason)
        {
            if (StopReason is not null)
                return false;
            StopReason = reason;
            Binding.Invalidate();
            return true;
        }
    }
}

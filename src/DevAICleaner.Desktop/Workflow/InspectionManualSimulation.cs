using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.ManualSelection;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class InspectionViewModel
{
    private static readonly TimeSpan ManualSimulationBudget = TimeSpan.FromSeconds(5);

    // This typed owner shares the slot with scan simulation, but never cancels its command.
    private sealed class ManualSimulationRun(CancellationToken offerLifetime) : IDisposable
    {
        private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(offerLifetime);
        internal CancellationToken Token => lifetime.Token;
        internal void Cancel() => lifetime.Cancel();
        public void Dispose() => lifetime.Dispose();
    }

    private ManualSimulationRun? ActiveManualSimulation => simulationRun as ManualSimulationRun;
    public AsyncRelayCommand SimulateManualFilesCommand { get; }
    public RelayCommand CancelManualSimulationCommand { get; }

    private bool CanSimulateManualFiles() => !manualPickActive && manualScanner is not null &&
        CurrentManualFiles is not null && simulationRun is null && folderRun is null && cleanupRun is null &&
        manualFiles.Rows.Any(row => row.IsMarked);

    private async Task SimulateManualFilesAsync()
    {
        if (!CanSimulateManualFiles() || CurrentManualFiles is not { } offer || manualScanner is not { } verifier)
            return;

        var selected = manualFiles.Rows.Where(row => row.IsMarked).Select(row => row.Evidence).ToImmutableArray();
        var revision = manualFileEditRevision;
        var expectedPreferences = preferences?.Snapshot;
        using var run = new ManualSimulationRun(offer.Token);
        using var elapsed = new CancellationTokenSource(ManualSimulationBudget, clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(run.Token, elapsed.Token);
        simulationRun = run;
        try
        {
            SetManualFiles(manualFiles with { Preview = null, Status = "Comprobando los archivos marcados en solo lectura…" });
            NotifySimulationSlotChanged();
            if (!OwnsRun())
                return;
            var preferencesVerified = await VerifyPreferencesAsync();
            if (!CanContinueAfterPreferenceCheck(preferencesVerified))
                return;

            var entries = ImmutableArray.CreateBuilder<SimulationEntry>(selected.Length);
            SkipReason? stop = null;
            foreach (var original in selected)
            {
                if (!OwnsRun())
                    return;
                ManualFileCheck check = default;
                if (stop is null)
                {
                    SkipReason? readStop = null;
                    if (!elapsed.IsCancellationRequested)
                    {
                        try
                        {
                            check = await verifier.CheckManualFileAsync(offer.Result, original.FullPath, offer.Restrictions, budget.Token);
                        }
                        catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
                        catch (Exception)
                        {
                            readStop = SkipReason.ObjectUnavailable;
                        }
                        if (!OwnsRun())
                            return;
                        preferencesVerified = await VerifyPreferencesAsync();
                        if (!CanContinueAfterPreferenceCheck(preferencesVerified))
                            return;
                        if (check.Failure is { } failure && StopsManualSimulation(failure))
                            readStop = failure;
                    }
                    // The Windows read may report cancellation from our elapsed token.
                    // Preserve the actual batch stop reason, including for the untouched tail.
                    stop = elapsed.IsCancellationRequested ? SkipReason.ElapsedLimit : readStop;
                }

                if (!OwnsRun())
                    return;
                var exclusion = stop ?? ManualExclusion(check, original);
                entries.Add(new(Path.GetFileName(original.FullPath), original.FullPath,
                    exclusion is null ? original.Metadata.Length : 0, RecyclingAvailable: false, exclusion, stop is null));
            }

            if (!OwnsRun())
                return;
            if (!preferencesVerified)
            {
                // The deadline prevented confirming the saved revision. Keep a report, but
                // remove every earlier match and its bytes; definite refusals stay refusals.
                for (var index = 0; index < entries.Count; index++)
                {
                    if (entries[index] is { Exclusion: null } match)
                        entries[index] = match with { EstimatedBytes = 0, Exclusion = SkipReason.ElapsedLimit, WasChecked = false };
                }
            }
            // Commit the report and release its owner before any binding can reenter.
            simulationRun = null;
            SetManualFiles(manualFiles with
            {
                Preview = new(stop is null, entries.MoveToImmutable()),
                Status = stop is null ? "Simulación manual finalizada." : "Simulación manual incompleta."
            });
            NotifySimulationSlotChanged();
        }
        finally
        {
            if (ReferenceEquals(simulationRun, run))
            {
                simulationRun = null;
                NotifyManualFileCommands();
                NotifySimulationSlotChanged();
            }
        }

        bool OwnsRun() => ReferenceEquals(simulationRun, run) && ReferenceEquals(CurrentManualFiles, offer) &&
            revision == manualFileEditRevision && !run.Token.IsCancellationRequested &&
            ReferenceEquals(expectedPreferences, preferences?.Snapshot);

        // Expiry permits an incomplete report, not a successful preference check.
        bool CanContinueAfterPreferenceCheck(bool verified) => OwnsRun() && (verified || elapsed.IsCancellationRequested);

        async Task<bool> VerifyPreferencesAsync() =>
            preferences is null || (!elapsed.IsCancellationRequested && await CheckPreferencesAsync(budget.Token));
    }

    private static bool StopsManualSimulation(SkipReason reason) => reason is SkipReason.ScanBusy or
        SkipReason.ElapsedLimit or SkipReason.Cancelled or SkipReason.IncompleteScan or SkipReason.InvalidRoot or
        SkipReason.UnsupportedVolume or SkipReason.SettingsUnavailable or SkipReason.ProtectionUnavailable or SkipReason.CatalogUnavailable;

    private static SkipReason? ManualExclusion(ManualFileCheck check, ManualFileEvidence original)
    {
        if (check.Failure is { } reason)
            return reason;
        return check.Evidence is { } current &&
            ReferenceEquals(original.Observation, current.Observation) && ReferenceEquals(original.Source, current.Source) &&
            string.Equals(original.FullPath, current.FullPath, StringComparison.Ordinal) &&
            original.Ancestors.SequenceEqual(current.Ancestors) && original.Metadata == current.Metadata
            ? null : SkipReason.SnapshotChanged;
    }

    private void CancelManualSimulation()
    {
        if (!DetachManualSimulation())
            return;
        SetManualFiles(manualFiles with { Status = "Simulación manual cancelada. No se modificaron los archivos." });
        NotifySimulationSlotChanged();
    }

    private bool DetachManualSimulation()
    {
        if (ActiveManualSimulation is not { } run)
            return false;
        simulationRun = null;
        run.Cancel();
        return true;
    }
}

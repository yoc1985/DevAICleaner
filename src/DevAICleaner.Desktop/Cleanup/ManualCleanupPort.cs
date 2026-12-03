using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Cleanup;

// Separate instances are composed for Recycle and Permanent Delete. This port cannot
// accept arbitrary paths, perform discovery, or expand the supplied manual observation.
internal interface IManualCleanupOperation
{
    // Pure, provisional display policy. Null means reviewable, not authorized.
    string? ReviewRefusal(ManualScanPlan plan, CleanItem item);

    // Revalidate this original observation against current native policy/identity.
    // Use the one-shot dispatcher gate to initiate the actual commit, not to reserve it.
    // Complete only after the operation settles, even if the UI requests a stop.
    Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission);
}

internal enum CleanupFileState { NotProcessed, Skipped, Failed, Uncertain, Completed }

internal readonly record struct CleanupFileResult(CleanupFileState State, string Reason, bool StopBatch = false);

internal sealed class CleanupItemAdmission(Func<Func<Task<CleanupFileResult>>, Task<CleanupFileResult>> commit)
{
    // The delegate starts the irreversible handoff synchronously on the inspection
    // dispatcher, then returns its settlement task. It must not queue a future commit.
    internal Task<CleanupFileResult> TryCommitAsync(Func<Task<CleanupFileResult>> beginCommit) => commit(beginCommit);
}

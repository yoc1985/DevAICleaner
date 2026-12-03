using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

[assembly: InternalsVisibleTo("DevAICleaner.Desktop")]

namespace DevAICleaner.Windows.Scanning;

/// <summary>
/// Synchronously enters the desktop dispatcher authority turn. Check the current confirmation
/// and invoke <paramref name="commit"/> inline on that turn, or return without invoking it to refuse.
/// Do not save the callback, use async-void, post a later commit, or synchronously wait for the worker on the UI.
/// </summary>
internal delegate void ManualPermanentCommitGate(Action commit);

internal static class PermanentCommit
{
    internal static ManualPermanentReason Run(object observationGate, Func<bool> isCurrent, CancellationToken token,
        ManualPermanentCommitGate dispatch, Action disposition)
    {
        var outcome = ManualPermanentReason.CommitRefused;
        ExceptionDispatchInfo? dispositionError = null;
        var pending = 1;
        try
        {
            // The dispatcher may wait for its authority turn. Never hold the scanner gate here.
            dispatch(() =>
            {
                lock (observationGate)
                {
                    if (Interlocked.Exchange(ref pending, 0) == 0)
                        return;
                    if (!isCurrent())
                    {
                        outcome = ManualPermanentReason.InvalidObservation;
                        return;
                    }
                    if (token.IsCancellationRequested)
                    {
                        outcome = ManualPermanentReason.Cancelled;
                        return;
                    }

                    // This is the first irreversible call, under the same gate that supersedes
                    // observations. It orders local authority, not external filesystem state.
                    try
                    {
                        disposition();
                        outcome = ManualPermanentReason.None;
                    }
                    catch (Exception error)
                    {
                        dispositionError = ExceptionDispatchInfo.Capture(error);
                    }
                }
            });
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            // Dispatcher shutdown or cancellation may prevent admission. A disposition that
            // already ran still owns its outcome; a dispatcher failure cannot replace it.
        }
        finally
        {
            Interlocked.Exchange(ref pending, 0);
            // Drain any callback that claimed the operation before it was sealed, even if a
            // dispatcher implementation violated the synchronous contract. The handle is still live.
            lock (observationGate) { }
        }

        dispositionError?.Throw();
        if (outcome == ManualPermanentReason.CommitRefused && token.IsCancellationRequested)
            return ManualPermanentReason.Cancelled;
        return outcome;
    }
}

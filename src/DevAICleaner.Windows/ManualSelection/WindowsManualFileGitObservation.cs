using DevAICleaner.Core;
using DevAICleaner.Windows.ManualSelection;

namespace DevAICleaner.Windows.Scanning;

// Point-in-time evidence only. It confers no authority to simulate or mutate the leaf.
internal sealed record ManualFileGitObservation(ManualFileEvidence File, ManualFileGitEvidence Git);

public sealed partial class WindowsScanner
{
    internal async Task<ManualFileGitObservation?> ObserveManualFileGitAsync(ScanResult observation, string fullPath,
        ScanSettings session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(session);
        ManualObservation owned;
        SavedManualSource saved;
        lock (ownerLock)
        {
            if (cancellationToken.IsCancellationRequested ||
                manualObservation is not { SavedSource: { } source } current ||
                !ReferenceEquals(current.Result, observation))
                return null;
            owned = current;
            saved = source;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, saved.Generation);
        var token = linked.Token;
        var wait = ScopeWait(null, token);
        var result = await ReadAsync(wait, token,
            () => ReadManualFileGit(owned, observation, saved, fullPath, session, wait, token).Proof,
            _ => null).ConfigureAwait(false);
        lock (ownerLock)
        {
            if (token.IsCancellationRequested || wait.DeadlineReached || !ReferenceEquals(manualObservation, owned))
                return null;
            // Only a scanner-issued observation can seed an action-specific offer. Recording
            // it here does not grant action authority or change generic picker outcomes.
            projectFileReviewSource = result is null ? null : new(owned, saved, result, session);
            return result;
        }
    }

    private (ManualFileGitObservation? Proof, SkipReason? Failure) ReadManualFileGit(ManualObservation owned,
        ScanResult observation, SavedManualSource saved, string fullPath, ScanSettings session, ScanWait wait,
        CancellationToken token, ManualFileGitEvidence? reviewedGit = null)
    {
        ManualFileGitEvidence? proof = null;
        var file = ReadManualFileCore(owned, observation, saved, fullPath, session, wait, token, CheckGit);
        return file.Evidence is { } evidence && proof is not null
            ? (new(evidence, proof), null)
            : (null, file.Failure ?? SkipReason.GitUnverified);

        void CheckGit(NodeChain chain, WindowsNode leaf, Action checkpoint, bool final)
        {
            for (var index = 0; index < chain.Nodes.Count; index++)
            {
                checkpoint();
                var directory = chain.Nodes[index];
                directory.RequireLiveFileIdentity();
                if (directory.ReadStamp().Created != owned.Plan.ExplicitFileAncestors[index].CreationFileTime)
                    throw new ScanIoException(SkipReason.ObjectChanged);
            }
            var current = ProjectFolderGitEvidence.ProbeFile(chain.Leaf, leaf, checkpoint);
            if (current is null || reviewedGit is not null && current != reviewedGit || final && current != proof)
                throw new ScanIoException(SkipReason.GitUnverified);
            proof = current;
        }
    }
}

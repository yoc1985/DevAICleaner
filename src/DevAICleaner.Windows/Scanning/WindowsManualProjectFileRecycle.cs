using DevAICleaner.Core;
using DevAICleaner.Core.ManualSelection;
using DevAICleaner.Windows.ManualSelection;
using DevAICleaner.Windows.Recycle;

namespace DevAICleaner.Windows.Scanning;

// Presentation only; callers cannot mint an actionable offer by constructing this object.
internal sealed class ProjectFileRecycleReview(string fullPath)
{
    internal string FullPath { get; } = fullPath;
    internal string GitNotice => "Se comprueban el índice y HEAD del repositorio conocido; no se puede descartar " +
        "un repositorio superpuesto que no sea detectable.";
}

public sealed partial class WindowsScanner
{
    private ProjectFileReviewSource? projectFileReviewSource;

    private sealed class ProjectFileReviewSource(ManualObservation owner, SavedManualSource saved,
        ManualFileGitObservation proof, ScanSettings session)
    {
        internal ManualObservation Owner { get; } = owner;
        internal SavedManualSource Saved { get; } = saved;
        internal ManualFileGitObservation Proof { get; } = proof;
        internal ScanSettings Session { get; } = session;
        internal ProjectFileRecycleReview? Offer { get; set; }
        internal CancellationToken Lifetime { get; set; }
        internal bool Consumed { get; set; }
    }

    // The local owner must cancel the lifetime on changes to the chosen file, saved scope,
    // preferences or confirmation owner. The scanner separately checks its own observation.
    internal Task<ProjectFileRecycleReview?> PrepareProjectFileRecycleAsync(ManualFileGitObservation reviewed,
        ScanSettings session, CancellationToken lifetime)
    {
        ProjectFileRecycleReview? offer = null;
        lock (ownerLock)
        {
            if (lifetime.CanBeCanceled && !lifetime.IsCancellationRequested &&
                projectFileReviewSource is { Offer: null } source && ReferenceEquals(source.Proof, reviewed) &&
                ReferenceEquals(source.Owner, manualObservation) && !source.Saved.Generation.IsCancellationRequested &&
                ReferenceEquals(source.Owner.Result, reviewed.File.Observation) &&
                ReferenceEquals(source.Saved.Selection, reviewed.File.Source) &&
                IsApprovedRootPlan(source.Owner.Plan, source.Saved.Selection) &&
                source.Session.DisabledRuleIds.ToHashSet(StringComparer.Ordinal).SetEquals(session.DisabledRuleIds) &&
                source.Session.ProtectedPaths.ToHashSet(StringComparer.Ordinal).SetEquals(session.ProtectedPaths) &&
                TryRecyclePath(reviewed.File.FullPath, out _))
            {
                source.Lifetime = lifetime;
                offer = source.Offer = new(reviewed.File.FullPath);
            }
        }
        return Task.FromResult(offer);
    }

    internal Task<ManualRecycleResult> RecycleProjectFileAsync(ProjectFileRecycleReview review,
        Func<ProjectFileRecycleReview, bool> confirmRecycle, ManualPermanentCommitGate commitGate, CancellationToken token) =>
        // A caller-supplied read context cannot reach the real adapter.
        context is not null ? Task.FromResult(ProjectRecycleStop(review.FullPath, ManualPermanentReason.InvalidObservation))
            : RecycleProjectFileAsync(review, confirmRecycle, commitGate, token, MoveManualFileToRecycleBinAsync);

    // Only the native transport is substitutable. Review, consent and both evidence reads are real.
    internal Task<ManualRecycleResult> RecycleProjectFileAsync(ProjectFileRecycleReview review,
        Func<ProjectFileRecycleReview, bool> confirmRecycle, ManualPermanentCommitGate commitGate,
        CancellationToken token, Func<string, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(confirmRecycle);
        ArgumentNullException.ThrowIfNull(commitGate);
        ArgumentNullException.ThrowIfNull(transport);
        var path = review.FullPath;
        ProjectFileReviewSource request;
        lock (ownerLock)
        {
            if (projectFileReviewSource is not { Consumed: false } source || !ReferenceEquals(source.Offer, review))
                return Task.FromResult(ProjectRecycleStop(path, ManualPermanentReason.InvalidObservation));
            source.Consumed = true;
            if (!ReferenceEquals(source.Owner, manualObservation) || source.Saved.Generation.IsCancellationRequested)
                return Task.FromResult(ProjectRecycleStop(path, ManualPermanentReason.InvalidObservation));
            request = source;
        }

        if (token.IsCancellationRequested || request.Lifetime.IsCancellationRequested)
            return Task.FromResult(ProjectRecycleStop(path, ManualPermanentReason.Cancelled));
        // Present on the local caller's turn, with neither the scanner lock nor native work running for this offer.
        bool confirmed;
        try { confirmed = confirmRecycle(review); }
        catch (Exception) { confirmed = false; }
        if (!confirmed)
            return Task.FromResult(ProjectRecycleStop(path, ManualPermanentReason.CommitRefused));

        return RunSerializedManualRecycleAsync(path, () => RecycleConfirmedProjectFileAsync(request, commitGate, token, transport));
    }

    private async Task<ManualRecycleResult> RecycleConfirmedProjectFileAsync(ProjectFileReviewSource request,
        ManualPermanentCommitGate dispatch, CancellationToken operationToken,
        Func<string, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        var reviewed = request.Proof.File;
        var path = reviewed.FullPath;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(operationToken, request.Lifetime,
            request.Saved.Generation);
        var token = lifetime.Token;
        if (Validate() is { } preflight)
            return preflight;

        return await SettleManualFileRecycleAsync(path, token, AdmitAtPreDelete,
            () => VerifyProjectRecycleOriginal(reviewed), transport).ConfigureAwait(false);

        bool OwnsReview() => ReferenceEquals(projectFileReviewSource, request) &&
            ReferenceEquals(manualObservation, request.Owner);

        bool Cancelled() => token.IsCancellationRequested || operationToken.IsCancellationRequested ||
            request.Lifetime.IsCancellationRequested || request.Saved.Generation.IsCancellationRequested;

        ManualRecycleResult? AdmitAtPreDelete()
        {
            // Take the dispatcher's authority turn first; it may wait. No scanner lock is held
            // across dispatch, and a successful turn is not permission to skip the bounded read.
            var dispatchReturned = false;
            var decision = PermanentCommit.Run(ownerLock, OwnsReview, token, turn =>
            {
                dispatch(turn);
                dispatchReturned = true;
            }, static () => { });
            if (decision != ManualPermanentReason.None)
                return ProjectRecycleStop(path, decision);
            // Unlike permanent disposition, no action has occurred on the dispatcher.
            return dispatchReturned ? Validate() : ProjectRecycleStop(path, ManualPermanentReason.CommitRefused);
        }

        ManualRecycleResult? Validate()
        {
            lock (ownerLock)
                if (!OwnsReview())
                    return ProjectRecycleStop(path, ManualPermanentReason.InvalidObservation);
            if (Cancelled())
                return ProjectRecycleStop(path, ManualPermanentReason.Cancelled);

            var wait = ScopeWait(null, token);
            (ManualFileGitObservation? Proof, SkipReason? Failure) current;
            try
            {
                // This is the only wait after the authority turn. ReadAsync will not queue
                // behind a busy scanner or publish a late result.
                current = ReadAsync(wait, token,
                    () => ReadManualFileGit(request.Owner, reviewed.Observation, request.Saved, path,
                        request.Session, wait, token, request.Proof.Git),
                    stop => (null, stop == ReadStop.Busy ? SkipReason.ScanBusy : SkipReason.ElapsedLimit))
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (IsReadFailure(ex) || ex is OperationCanceledException)
            {
                current = (null, SkipReason.ObjectUnavailable);
            }
            lock (ownerLock)
            {
                if (!OwnsReview())
                    return ProjectRecycleStop(path, ManualPermanentReason.InvalidObservation);
                if (Cancelled())
                    return ProjectRecycleStop(path, ManualPermanentReason.Cancelled);
                if (current.Failure == SkipReason.ScanBusy)
                    return ProjectRecycleStop(path, ManualPermanentReason.Busy);
                if (wait.DeadlineReached)
                    return Reject(SkipReason.ElapsedLimit);
                if (current.Proof?.File is not { } fresh)
                    return Reject(current.Failure ?? SkipReason.ObjectUnavailable);
                return fresh.FullPath == path && fresh.Metadata == reviewed.Metadata &&
                    fresh.Ancestors.SequenceEqual(reviewed.Ancestors) && ReferenceEquals(fresh.Source, reviewed.Source) &&
                    ReferenceEquals(fresh.Observation, reviewed.Observation)
                    ? null : Reject(SkipReason.SnapshotChanged);
            }
        }

        ManualRecycleResult Reject(SkipReason detail) => new(path, ManualRecycleStatus.Rejected,
            detail == SkipReason.ProtectionUnavailable ? ManualPermanentReason.PolicyChanged :
                IoFailure(new ScanIoException(detail)), detail, StopsBatch: true);
    }

    private bool VerifyProjectRecycleOriginal(ManualFileEvidence reviewed)
    {
        // Settlement records what is physically present, not whether consent or Git authority survives.
        // It never opens any handle for disposition.
        var wait = ScopeWait(null, CancellationToken.None);
        try { return ReadAsync(wait, CancellationToken.None, ReadOriginal, _ => false).GetAwaiter().GetResult(); }
        catch (Exception ex) when (IsReadFailure(ex) || ex is ScanIoException or ScanPolicyException or OperationCanceledException)
        {
            return false;
        }

        bool ReadOriginal()
        {
            void Check() => Checkpoint(wait);
            if (!TryRecyclePath(reviewed.FullPath, out var file))
                return false;
            var metadata = reviewed.Metadata;
            Native.RequireManualDrive(file.Drive, metadata.Identity.VolumeId);
            using var chain = NodeChain.Open(file, metadata.Identity.VolumeId, Check);
            if (chain.Nodes.Count != reviewed.Ancestors.Length + 1)
                return false;
            for (var index = 0; index < reviewed.Ancestors.Length; index++)
            {
                Check();
                var ancestor = chain.Nodes[index];
                ancestor.RequireLiveFileIdentity();
                if (ManualFileComponent(ancestor) != reviewed.Ancestors[index] ||
                    ancestor.ReadStamp().Created != reviewed.Ancestors[index].CreationFileTime)
                    return false;
            }
            var leaf = chain.Leaf;
            leaf.RequireLiveFileIdentity();
            leaf.RequireUnnamedStream();
            leaf.GuardChain();
            var stamp = leaf.ReadStamp();
            Native.RequireManualDrive(file.Drive, metadata.Identity.VolumeId);
            Check();
            return leaf.FullPath == reviewed.FullPath &&
                metadata == new ManualFileMetadata(leaf.Identity, stamp.Created, stamp.Written, stamp.Changed,
                    stamp.Size, stamp.Attributes, stamp.Links);
        }
    }

    private static ManualRecycleResult ProjectRecycleStop(string path, ManualPermanentReason reason) =>
        new(path, ManualRecycleStatus.NotProcessed, reason, StopsBatch: true);
}

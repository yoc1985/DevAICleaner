using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

// Presentation only. Identity of the offer, not its fields, binds it to the scanner's pending review.
internal sealed class ProjectFolderRecycleReview(string fullPath)
{
    internal string FullPath { get; } = fullPath;
    internal string ActionText => "Mover a la Papelera (sin eliminación definitiva).";
    internal string WholeFolderText => "La acción incluye toda la carpeta. Si otro programa agrega archivos " +
        "después de la última comprobación, Windows también puede moverlos a la Papelera.";
    internal string GitNotice => "Se comprueban el índice y HEAD del repositorio conocido; no se puede descartar " +
        "un repositorio superpuesto que no sea detectable.";
}

internal enum ProjectFolderRecycleStatus { NotHandedOff, RefusedOriginalVerified, Indeterminate, Recycled }

internal readonly record struct ProjectFolderRecycleResult(ProjectFolderRecycleStatus Status, string? ShellDetail = null,
    string? PreflightDetail = null);

public sealed partial class WindowsScanner
{
    private static readonly TimeSpan ProjectFolderRecycleReviewLifetime = TimeSpan.FromMinutes(2);
    private long folderRecycleRevision;
    private PendingFolderRecycle? pendingFolderRecycle;

    private sealed record PendingFolderRecycle(ProjectFolderRecycleReview Review, PreparedManualScan Plan,
        ProjectFolderSnapshot Snapshot, ProjectFolderRecycleTarget Target, CancellationToken Lifetime, long Started, long Revision);

    // Qualification seam only. Pass the entire marked set, not a filtered list of eligible roots.
    // Its owner must cancel the lifetime on any change of marks, scope, scan, preferences or owner.
    internal async Task<ProjectFolderRecycleReview?> PrepareProjectFolderRecycleAsync(ManualScanPlan plan,
        ImmutableArray<DotnetCleanupFolderEvidence> marked, CancellationToken lifetime)
    {
        long revision;
        lock (ownerLock)
        {
            revision = ++folderRecycleRevision;
            pendingFolderRecycle = null;
        }
        if (marked.IsDefaultOrEmpty || marked is not [var finding])
            return null;
        var request = await ReadRecycleRequestAsync(plan, finding, lifetime, clock.GetTimestamp(), revision)
            .ConfigureAwait(false);
        lock (ownerLock)
        {
            if (request is null || !IsLive(request))
                return null;
            pendingFolderRecycle = request;
            return request.Review;
        }
    }

    private async Task<PendingFolderRecycle?> ReadRecycleRequestAsync(ManualScanPlan plan,
        DotnetCleanupFolderEvidence finding, CancellationToken lifetime, long started, long revision)
    {
        if (context is not null && !isolatedPermanentFixture || !lifetime.CanBeCanceled || lifetime.IsCancellationRequested ||
            ExactProjectFolderPlan(plan, finding) is not { } prepared || !TryRecyclePath(finding.FullPath, out _))
            return null;

        var wait = new ScanWait(prepared.Request.Limits.MaxElapsed, lifetime, null);
        var snapshot = await ReadAsync(wait, lifetime,
            () => ReadProjectFolderSnapshot(prepared, finding, wait, requireRecycleRule: true), _ => null).ConfigureAwait(false);
        if (snapshot?.Tree.Entries is not { Length: >= 2 and <= 11 } entries ||
            entries.Any(entry => Path.Combine(finding.FullPath, entry.RelativePath).Length > RecycleMaxPath))
            return null;

        var review = new ProjectFolderRecycleReview(finding.FullPath);
        var target = new ProjectFolderRecycleTarget(review.FullPath, snapshot.Git.Candidate.VolumeId,
            entries.Where(entry => !entry.Directory).Sum(entry => entry.Stamp.Size));
        return new(review, prepared, snapshot, target, lifetime, started, revision);
    }

    // ExactProjectFolderPlan admits only direct bin and obj children of one selected project.
    // Keep both snapshots private and the native slot held until the last receipt settles.
    internal async Task<ProjectFolderRecycleResult?[]> RecycleProjectFolderPairAsync(ManualScanPlan plan,
        ImmutableArray<DotnetCleanupFolderEvidence> marked, CancellationToken lifetime,
        Func<ProjectFolderRecycleReview, ProjectFolderRecycleReview, Task<bool>> confirm,
        Func<Task<bool>> stillCurrent,
        Func<ProjectFolderRecycleTarget, Func<bool>, CancellationToken, Task<RecycleResult>>? testTransport)
    {
        var results = new ProjectFolderRecycleResult?[2];
        if (marked.IsDefaultOrEmpty || marked is not [{ Kind: DotnetCleanupFolderKind.Bin }, { Kind: DotnetCleanupFolderKind.RestoreObj }] ||
            Interlocked.CompareExchange(ref activeManualRecycle, 1, 0) != 0)
            return results;

        var index = 0;
        var handingOff = false;
        try
        {
            long revision;
            lock (ownerLock)
            {
                revision = ++folderRecycleRevision;
                pendingFolderRecycle = null;
            }
            var started = clock.GetTimestamp();
            var requests = new PendingFolderRecycle[2];
            for (index = 0; index < requests.Length; index++)
            {
                var request = await ReadRecycleRequestAsync(plan, marked[index], lifetime, started, revision);
                if (request is null)
                {
                    results[index] = new(ProjectFolderRecycleStatus.NotHandedOff);
                    return results;
                }
                requests[index] = request;
            }
            lock (ownerLock)
                if (!IsLive(requests[0]))
                    return results;
            if (!await confirm(requests[0].Review, requests[1].Review))
                return results;

            for (index = 0; index < requests.Length; index++)
            {
                var request = requests[index];
                var refusal = await Task.Run(() => CheckFolderSharing(request) ??
                    (SafeRecycleBinService.CheckProjectFolder(request.Target, requests.Sum(item => item.Target.PayloadBytes)) is { } rejected
                        ? new ProjectFolderRecycleResult(ProjectFolderRecycleStatus.NotHandedOff, PreflightDetail: rejected.Detail)
                        : (ProjectFolderRecycleResult?)null));
                if (refusal.HasValue)
                {
                    results[index] = refusal;
                    return results;
                }
            }

            var transport = testTransport ?? new SafeRecycleBinService().MoveProjectFolderToRecycleBinAsync;
            for (index = 0; index < requests.Length; index++)
            {
                if (!await stillCurrent())
                    break;
                var request = requests[index];
                handingOff = true;
                var result = await Task.Run(() => RecycleConfirmedFolderAsync(request, transport));
                handingOff = false;
                results[index] = result;
                if (result.Status != ProjectFolderRecycleStatus.Recycled)
                    break;
            }
        }
        catch (Exception)
        {
            if (handingOff)
                results[index] = new(ProjectFolderRecycleStatus.Indeterminate);
        }
        finally
        {
            Volatile.Write(ref activeManualRecycle, 0);
        }
        return results;
    }

    // A caller may present this exact single-folder Recycle review once;
    // a permanent review or a marked row cannot be used to call it.
    internal Task<ProjectFolderRecycleResult> RecycleProjectFolderAsync(ProjectFolderRecycleReview? review,
        Func<ProjectFolderRecycleReview, bool> confirmRecycle) =>
        RecycleProjectFolderAsync(review, confirmRecycle, static (target, approve, token) =>
            new SafeRecycleBinService().MoveProjectFolderToRecycleBinAsync(target, approve, token));

    // Only the native transport is substitutable. Call approve synchronously at the point of native admission.
    internal async Task<ProjectFolderRecycleResult> RecycleProjectFolderAsync(ProjectFolderRecycleReview? review,
        Func<ProjectFolderRecycleReview, bool> confirmRecycle,
        Func<ProjectFolderRecycleTarget, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        ProjectFolderRecycleResult stopped = new(ProjectFolderRecycleStatus.NotHandedOff);
        PendingFolderRecycle request;
        lock (ownerLock)
        {
            if (pendingFolderRecycle is not { } pending || !ReferenceEquals(pending.Review, review))
                return stopped;
            (request, pendingFolderRecycle) = (pending, null);
            if (!IsLive(request))
                return stopped;
        }
        if (Interlocked.CompareExchange(ref activeManualRecycle, 1, 0) != 0)
            return stopped;

        try
        {
            // Run the action-specific presentation on the caller's turn, with no scanner lock held.
            bool confirmed;
            try { confirmed = confirmRecycle(request.Review); }
            catch (Exception) { return stopped; }
            if (!confirmed)
                return stopped;
            return await Task.Run(() => RecycleConfirmedFolderAsync(request, transport)).ConfigureAwait(false);
        }
        finally
        {
            // Cancellation cannot release the slot while native work or verification is still running.
            Volatile.Write(ref activeManualRecycle, 0);
        }
    }

    private async Task<ProjectFolderRecycleResult> RecycleConfirmedFolderAsync(PendingFolderRecycle request,
        Func<ProjectFolderRecycleTarget, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        var budget = request.Plan.Request.Limits.MaxElapsed;
        var wait = new ScanWait(budget, request.Lifetime, null);
        if (CheckFolderSharing(request, wait) is { } refusal)
            return refusal;

        var invoked = 0;
        var open = true;
        var approved = false;
        RecycleResult native;
        try { native = await transport(request.Target, ApproveAtPreDelete, request.Lifetime).ConfigureAwait(false); }
        catch (Exception) { return new(ProjectFolderRecycleStatus.Indeterminate); }
        finally { lock (ownerLock) open = false; }

        if (native.Status == RecycleStatus.Recycled && approved)
            return new(ProjectFolderRecycleStatus.Recycled, native.Detail);
        if ((native.Status == RecycleStatus.Cancelled ||
            !approved && native.Status is RecycleStatus.Refused or RecycleStatus.AdmissionRefused) &&
            ReadMatches(request, new ScanWait(budget, CancellationToken.None, null)))
            return new(ProjectFolderRecycleStatus.RefusedOriginalVerified, native.Detail);
        return new(ProjectFolderRecycleStatus.Indeterminate, native.Detail);

        bool ApproveAtPreDelete()
        {
            if (Interlocked.Exchange(ref invoked, 1) != 0 || !ValidateLiveSnapshot(request, wait))
                return false;
            lock (ownerLock)
            {
                // No owner delegate or other preflight after this check. The check is not a
                // descendant freeze; the read handles have closed so Shell can move the root.
                approved = open && !wait.IsStopped() && IsLive(request);
                return approved;
            }
        }
    }

    private ProjectFolderRecycleResult? CheckFolderSharing(PendingFolderRecycle request, ScanWait? existing = null)
    {
        var wait = existing ?? new ScanWait(request.Plan.Request.Limits.MaxElapsed, request.Lifetime, null);
        var sharingViolation = false;
        var exactOriginal = ValidateLiveSnapshot(request, wait, ProbeDeleteSharing);
        if (sharingViolation)
            return new(exactOriginal ? ProjectFolderRecycleStatus.RefusedOriginalVerified : ProjectFolderRecycleStatus.NotHandedOff,
                PreflightDetail: "Windows rechazó la comprobación de uso compartido antes de enviar la carpeta a la Papelera.");
        if (!exactOriginal)
            return new(ProjectFolderRecycleStatus.NotHandedOff);

        return null;

        void ProbeDeleteSharing(WindowsNode project, ProjectFolderGitEvidence git, CatalogSnapshot? catalog, ScanOperation operation)
        {
            var entries = request.Snapshot.Tree.Entries;
            if (git != request.Snapshot.Git || !SameCleanupRevision(request.Snapshot.Catalog, catalog))
                throw new ScanIoException(SkipReason.SnapshotChanged);
            // A successful directory probe is closed before pinning the directory with
            // our ordinary read handle for the remaining parent-relative opens.
            if (!operation.TryReserveDotnetFolderProbeEntries(entries.Length + entries.Count(entry => entry.Directory)))
                throw new ScanIoException(SkipReason.EntryLimit);
            sharingViolation = !HasProjectFolderDeleteSharing(project, ProjectFolderName(request.Snapshot.Tree.Kind)!,
                entries, () => Checkpoint(wait));
        }
    }

    private bool ValidateLiveSnapshot(PendingFolderRecycle request, ScanWait wait,
        Action<WindowsNode, ProjectFolderGitEvidence, CatalogSnapshot?, ScanOperation>? beforeManifestRead = null)
    {
        lock (ownerLock)
            if (!IsLive(request))
                return false;
        if (!ReadMatches(request, wait, beforeManifestRead))
            return false;
        lock (ownerLock)
            return !wait.IsStopped() && IsLive(request);
    }

    private bool ReadMatches(PendingFolderRecycle request, ScanWait readWait,
        Action<WindowsNode, ProjectFolderGitEvidence, CatalogSnapshot?, ScanOperation>? beforeManifestRead = null) =>
        request.Snapshot.Matches(ReadProjectFolderSnapshot(request.Plan, request.Snapshot.Tree, readWait,
            requireRecycleRule: true, beforeManifestRead: beforeManifestRead)) && !readWait.IsStopped();

    // Only the reviewed entries, in parent-before-child order. Do not enumerate, probe
    // prerequisites outside this tree, or keep any probe handle for the Shell to use.
    private static bool HasProjectFolderDeleteSharing(WindowsNode project, string name,
        ImmutableArray<DotnetCleanupEntry> entries, Action checkpoint)
    {
        var directories = new Dictionary<string, WindowsNode>(StringComparer.Ordinal);
        var held = new Stack<WindowsNode>();
        try
        {
            foreach (var entry in entries)
            {
                checkpoint();
                var root = entry.RelativePath.Length == 0;
                var parent = root ? project : directories[Path.GetDirectoryName(entry.RelativePath)!];
                var component = root ? name : Path.GetFileName(entry.RelativePath);
                if (!parent.ProbeProjectFolderDeleteSharing(component, entry))
                    return false;
                if (!entry.Directory)
                    continue;

                checkpoint();
                var node = parent.Open(component, entry.Identity.FileId, exactName: true);
                held.Push(node);
                if (!node.Directory || node.Identity != entry.Identity || node.Initial != entry.Stamp)
                    throw new ScanIoException(SkipReason.SnapshotChanged);
                directories.Add(entry.RelativePath, node);
            }
            return true;
        }
        finally
        {
            foreach (var node in held)
                node.Dispose();
        }
    }

    // Called under ownerLock; the owner retires the captured lifetime on selection/scope changes.
    private bool IsLive(PendingFolderRecycle request) => request.Revision == folderRecycleRevision &&
        !request.Lifetime.IsCancellationRequested && clock.GetElapsedTime(request.Started) < ProjectFolderRecycleReviewLifetime;
}

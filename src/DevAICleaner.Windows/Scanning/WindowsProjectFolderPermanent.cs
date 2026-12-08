using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal enum ProjectFolderPermanentStatus { Refused, Deleted, Partial, Indeterminate }

internal readonly record struct ProjectFolderPermanentResult(ProjectFolderPermanentStatus Status,
    ManualPermanentReason Reason, int ConfirmedRemoved, SkipReason? Detail = null);

public sealed partial class WindowsScanner
{
    private Action? observeHeldFolderPreflight;

    internal static WindowsScanner CreateIsolatedProjectFolderPermanentScanner(ScanProtectionContext fixture,
        TimeProvider clock, Action observeHeldPreflight)
    {
        var scanner = CreateIsolatedPermanentScanner(fixture, clock);
        scanner.observeHeldFolderPreflight = observeHeldPreflight;
        return scanner;
    }

    // The local owner must supply the live, action-specific authority turn for this exact review.
    // A snapshot is comparison evidence, not consent. The scanner accepts it at most once.
    internal Task<ProjectFolderPermanentResult> DeleteProjectFolderPermanentAsync(ManualScanPlan plan,
        ProjectFolderSnapshot reviewed, ManualPermanentCommitGate commitGate, Func<bool> hasLiveConsent,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(commitGate);
        ArgumentNullException.ThrowIfNull(hasLiveConsent);
        long revision;
        PreparedManualScan prepared;
        lock (ownerLock)
        {
            if (context is not null && !isolatedPermanentFixture || !token.CanBeCanceled ||
                latestFolderObservation is not { } latest || !ReferenceEquals(latest.Plan, plan) ||
                !ReferenceEquals(latest.Snapshot, reviewed))
                return Refused(ManualPermanentReason.InvalidObservation);

            prepared = latest.Plan;
            revision = folderObservationRevision;
            latestFolderObservation = null;
        }
        if (token.IsCancellationRequested)
            return Refused(ManualPermanentReason.Cancelled);
        if (Interlocked.CompareExchange(ref activePermanentOperation, 1, 0) != 0)
            return Refused(ManualPermanentReason.Busy);

        var wait = new ScanWait(prepared.Request.Limits.MaxElapsed, token, null);
        // Do not detach on timeout/revocation. Close and verify any already accepted disposition.
        return Task.Run(() =>
        {
            try { return DisposeProjectFolder(prepared, reviewed, revision, commitGate, hasLiveConsent, wait, token); }
            finally { Volatile.Write(ref activePermanentOperation, 0); }
        });

        static Task<ProjectFolderPermanentResult> Refused(ManualPermanentReason reason) =>
            Task.FromResult(new ProjectFolderPermanentResult(ProjectFolderPermanentStatus.Refused, reason, 0));
    }

    private ProjectFolderPermanentResult DisposeProjectFolder(PreparedManualScan plan, ProjectFolderSnapshot reviewed,
        long revision, ManualPermanentCommitGate gate, Func<bool> hasLiveConsent, ScanWait wait, CancellationToken token)
    {
        const CleanMode mode = CleanMode.AiDev;
        var confirmed = 0;
        var committed = false;
        var opened = new Dictionary<string, WindowsNode>(StringComparer.Ordinal);
        var acquisitionOrder = new List<WindowsNode>();
        NodeChain? anchorChain = null;
        var anchor = plan.Roots[0].Target;
        var remaining = 0;
        try
        {
            var name = ProjectFolderName(reviewed.Tree.Kind);
            // Current recognizers admit at most one bin root, two configurations each with one
            // target and three files, or one obj root with five restore artifacts.
            if (name is null || reviewed.Tree.Entries.Length is < 2 or > 11)
                return Stopped(ManualPermanentReason.Ineligible);
            _ = RequirePolicy();
            var scan = RunDotnetFolderScan(plan, wait);
            // Ordinal parent paths precede their children on acquisition. Reverse that order for
            // disposition, closing and confirming each child before admitting its parent.
            var manifest = reviewed.Tree.Entries;
            for (var index = manifest.Length - 1; index >= 0; index--)
            {
                Check();
                var entry = manifest[index];
                var consentExpired = false;
                var decision = PermanentCommit.Run(ownerLock, () => revision == folderObservationRevision, token, Dispatch, () =>
                {
                    var policy = RequirePolicy();
                    if (anchorChain is null)
                        Preflight(policy, name, scan);

                    anchor.Match(anchorChain!.Leaf, Check);
                    VerifyHeldTree(policy);
                    var node = opened[entry.RelativePath];
                    if (node.Directory && opened.Values.Any(other => ReferenceEquals(other.Parent, node)))
                        throw new ScanIoException(SkipReason.SnapshotChanged);
                    _ = RequirePolicy();
                    node.GuardChain();
                    node.RequireLiveFileIdentity();
                    if (node.Directory)
                        node.RequireNoDirectoryDataStreams();
                    else
                    {
                        node.RequireUnnamedStream();
                        if (node.ReadStamp() != node.Initial)
                            throw new ScanIoException(SkipReason.SnapshotChanged);
                    }
                    if (confirmed == 0)
                    {
                        observeHeldFolderPreflight?.Invoke();
                        // Finish the reviewed Git proof with the exclusive tree still held.
                        // Stay in the same authority turn: only the final checkpoint and native call follow.
                        if (ProjectFolderGitEvidence.ProbeHeld(anchorChain.Leaf, name, opened.Values, Check) != reviewed.Git)
                            throw new ScanIoException(SkipReason.GitUnverified);
                    }
                    Check();
                    // Preflight can outlast the Desktop review even when the scan budget remains.
                    if (!hasLiveConsent())
                    {
                        consentExpired = true;
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    node.SetPermanentDisposition();
                    committed = true;
                });
                if (decision != ManualPermanentReason.None)
                    return Stopped(decision);
                if (consentExpired)
                    return Stopped(ManualPermanentReason.CommitRefused);

                var disposed = opened[entry.RelativePath];
                disposed.Dispose();
                var parent = disposed.Parent!;
                parent.GuardChain();
                try
                {
                    using var present = parent.Open(disposed.Name, exactName: true);
                    return Stopped(ManualPermanentReason.CompletionUnverified);
                }
                catch (ScanIoException ex) when (ex.NotFound)
                {
                    parent.GuardChain();
                    Native.RequireManualDrive(anchor.Path.Drive, anchor.Identity.VolumeId);
                }
                opened.Remove(entry.RelativePath);
                confirmed++;
                committed = false;
            }
            return new(ProjectFolderPermanentStatus.Deleted, ManualPermanentReason.None, confirmed);
        }
        catch (OperationCanceledException)
        {
            return token.IsCancellationRequested ? Stopped(ManualPermanentReason.Cancelled, SkipReason.Cancelled)
                : Stopped(ManualPermanentReason.Unavailable, SkipReason.ElapsedLimit);
        }
        catch (ScanPolicyException ex)
        {
            return Stopped(ex.Reason == SkipReason.SnapshotChanged ? ManualPermanentReason.PolicyChanged
                : ManualPermanentReason.PolicyUnavailable, ex.Reason);
        }
        catch (ScanIoException ex) { return Stopped(IoFailure(ex), ex.Reason); }
        catch (PermanentDispositionException ex)
        {
            if (ex.Error.NativeError is not (5 or 32 or 33 or 145 or 303))
                return new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified,
                    confirmed, ex.Error.Reason);
            return Stopped(IoFailure(ex.Error, ManualPermanentReason.NativeFailure), ex.Error.Reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or ArgumentException)
        {
            return Stopped(ManualPermanentReason.Unavailable);
        }
        finally
        {
            for (var i = acquisitionOrder.Count - 1; i >= 0; i--)
                acquisitionOrder[i].Dispose();
            anchorChain?.Dispose();
        }

        void Check() => Checkpoint(wait);

        void Dispatch(Action admit)
        {
            // An authority callback failure cannot grant consent or erase an admitted native result.
            try { gate(admit); }
            catch (Exception) { }
        }

        ProjectFolderPermanentResult Stopped(ManualPermanentReason reason, SkipReason? detail = null) => committed
            ? new(ProjectFolderPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified, confirmed, detail)
            : new(confirmed == 0 ? ProjectFolderPermanentStatus.Refused : ProjectFolderPermanentStatus.Partial,
                reason, confirmed, detail);

        EffectiveScanPolicy RequirePolicy()
        {
            // The plan's legacy cleanup-policy slot is only populated for General file actions.
            // The folder review captures its own catalog revision using the same fail-closed loader.
            var (policy, catalog) = ReloadPermanentPolicy(plan, Check);
            if (!ProjectFolderPolicyMatches(plan, policy, catalog) || !SameCleanupRevision(reviewed.Catalog, catalog) ||
                catalog is not null && !catalog.Catalog.ForMode(mode).Any(rule =>
                    ReferenceEquals(rule.FactoryRuleForVerification, policy.Catalog.Development)))
                throw new ScanPolicyException(SkipReason.SnapshotChanged);
            return policy;
        }

        void Preflight(EffectiveScanPolicy policy, string name, ScanOperation scan)
        {
            var environment = new ScanEnvironment(context, Check, scoped: true);
            anchorChain = ManualRootAnchor.Open(environment, policy.Protection, anchor.Path, mode, Check, anchor.VolumeRoot);
            var project = anchorChain.Leaf;
            anchor.Match(project, Check);
            RequireGit(project);
            var fresh = scan.ReadSelectedDotnetFolder(reviewed.Tree, (liveProject, candidate) =>
            {
                anchor.Match(liveProject, Check);
                if (candidate.Identity != reviewed.Git.Candidate)
                    throw new ScanIoException(SkipReason.ObjectChanged);
                RequireGit(liveProject);
            });
            Check();
            if (fresh is null)
                throw new ScanIoException(SkipReason.SnapshotChanged);
            remaining = scan.RemainingDotnetFolderEntries;
            var count = fresh.Entries.Length;
            // Reserve enough for all opens and exact membership sweeps on an unchanged tree.
            if (remaining < count * (count + 1) / 2)
                throw new ScanIoException(SkipReason.EntryLimit);

            // Git and the layout reader hold share-read handles. They must be closed before
            // opening exclusive disposition handles. Independently compare every action handle
            // and its complete membership/bytes before using any of them to mutate the tree.
            foreach (var entry in reviewed.Tree.Entries)
            {
                ChargeEntry();
                var parent = entry.RelativePath.Length == 0 ? project : opened[Path.GetDirectoryName(entry.RelativePath)!];
                var component = entry.RelativePath.Length == 0 ? name : Path.GetFileName(entry.RelativePath);
                var node = parent.OpenForProjectFolderDisposition(component, entry);
                acquisitionOrder.Add(node);
                opened.Add(entry.RelativePath, node);
                if (node.Identity != entry.Identity || node.Directory != entry.Directory || node.Initial != entry.Stamp)
                    throw new ScanIoException(SkipReason.SnapshotChanged);
                if (!node.Directory && Convert.ToHexString(SHA256.HashData(node.ReadStableBytes(2 * 1024 * 1024, Check))) != entry.Sha256)
                    throw new ScanIoException(SkipReason.SnapshotChanged);
            }

            void RequireGit(WindowsNode liveProject)
            {
                if (ProjectFolderGitEvidence.Probe(liveProject, name, Check) != reviewed.Git)
                    throw new ScanIoException(SkipReason.GitUnverified);
            }
        }

        void ChargeEntry()
        {
            Check();
            if (remaining-- <= 0)
                throw new ScanIoException(SkipReason.EntryLimit);
        }

        void VerifyHeldTree(EffectiveScanPolicy policy)
        {
            foreach (var node in opened.Values)
            {
                Check();
                node.GuardChain();
                node.RequireLiveFileIdentity();
                var stamp = node.ReadStamp();
                if ((stamp.Attributes & WindowsNode.UnsafeFileAttributes) != 0 || stamp.Links != 1)
                    throw new ScanIoException(SkipReason.UnsafeFile);
                var found = new DirectoryEntry(node.Name, node.Identity.FileId, stamp.Attributes);
                if (policy.Protection.CheckEntry(node.Parent!, found, mode) is { } omission)
                    throw new ScanIoException(omission);
                if (!node.Directory)
                {
                    node.RequireUnnamedStream();
                    if (stamp != node.Initial)
                        throw new ScanIoException(SkipReason.SnapshotChanged);
                    continue;
                }

                node.RequireNoDirectoryDataStreams();
                // Removing our own children can change directory timestamps. Verify its live
                // identity, stable metadata and exact remaining children without assuming otherwise.
                if (stamp.Created != node.Initial.Created || stamp.Attributes != node.Initial.Attributes ||
                    confirmed == 0 && stamp != node.Initial)
                    throw new ScanIoException(SkipReason.SnapshotChanged);
                var children = opened.Values.Where(child => ReferenceEquals(child.Parent, node)).ToDictionary(
                    child => child.Name, child => new DirectoryEntry(child.Name, child.Identity.FileId, child.Initial.Attributes),
                    StringComparer.Ordinal);
                foreach (var actual in node.Entries(Check, stamp))
                {
                    ChargeEntry();
                    if (!children.Remove(actual.Name, out var expected) || actual != expected)
                        throw new ScanIoException(SkipReason.SnapshotChanged);
                }
                if (children.Count != 0)
                    throw new ScanIoException(SkipReason.SnapshotChanged);
            }
        }
    }
}

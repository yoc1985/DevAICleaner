using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

public sealed partial class WindowsScanner : IReadOnlyScanner
{
    private readonly ScanProtectionContext? context;
    private readonly TimeProvider clock;
    private readonly object ownerLock = new();
    private Task? activeRead;
    private readonly Func<ScanRequest, Func<bool>, IProgress<ScanProgress>?, ScanResult>? testRead;

    internal Task? ActiveRead
    {
        get { lock (ownerLock) return activeRead; }
    }

    internal WindowsScanner(Func<ScanRequest, Func<bool>, IProgress<ScanProgress>?, ScanResult> read)
        : this() => testRead = read;

    public WindowsScanner() => clock = TimeProvider.System;

    /// <summary>Uses the supplied trusted context; intended for isolated hosts and tests.</summary>
    public WindowsScanner(ScanProtectionContext context, TimeProvider? clock = null)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.clock = clock ?? TimeProvider.System;
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default,
        IProgress<ScanProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var wait = new ScanWait(request.Limits.MaxElapsed, cancellationToken, progress);
        return await ReadAsync(wait, cancellationToken, () =>
            testRead is { } read
                ? read(request, wait.IsStopped, wait)
                : new ScanOperation(request, context, clock, wait.IsStopped, wait).Run(),
            stop => stop switch
            {
                ReadStop.Cancelled => wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled),
                ReadStop.Busy => wait.Stop(ScanStatus.Refused, SkipReason.ScanBusy),
                _ => wait.Stop(ScanStatus.Partial, SkipReason.ElapsedLimit)
            }).ConfigureAwait(false);
    }

    private enum ReadStop { Busy, Cancelled, Elapsed }

    private async Task<T> ReadAsync<T>(ScanWait wait, CancellationToken cancellationToken,
        Func<T> operation, Func<ReadStop, T> stopped, Action<T>? discard = null)
    {
        T Interrupt(ReadStop reason)
        {
            wait.Close();
            return stopped(reason);
        }

        if (cancellationToken.IsCancellationRequested)
            return Interrupt(ReadStop.Cancelled);

        Task<ReadOutcome<T>> read;
        lock (ownerLock)
        {
            if (activeRead is { IsCompleted: false })
                return Interrupt(ReadStop.Busy);

            read = Task.Run(() => RunRead(wait, operation));
            activeRead = read;
            _ = read.ContinueWith(ReleaseRead, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // WaitAsync governs the caller, not the actual read. Only completion relinquishes the slot.
        var delivered = false;
        try
        {
            ReadOutcome<T> outcome;
            try
            {
                outcome = await read.WaitAsync(wait.Remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return Interrupt(cancellationToken.IsCancellationRequested ? ReadStop.Cancelled : ReadStop.Elapsed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Interrupt(ReadStop.Cancelled);
            }
            if (cancellationToken.IsCancellationRequested)
                return Interrupt(ReadStop.Cancelled);
            if (wait.DeadlineReached || !outcome.Started)
                return Interrupt(ReadStop.Elapsed);
            outcome.Error?.Throw();
            delivered = true;
            return outcome.Result!;
        }
        finally
        {
            wait.Close();
            if (!delivered && discard is not null)
            {
                // A bind that finished just as its caller left cannot leak its retained handles.
                _ = read.ContinueWith(done =>
                {
                    if (done.IsCompletedSuccessfully && done.Result is { Started: true, Error: null } late)
                        discard(late.Result!);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private static ReadOutcome<T> RunRead<T>(ScanWait wait, Func<T> operation)
    {
        try
        {
            if (wait.IsStopped())
                return default;
            return new(true, operation(), null);
        }
        catch (Exception ex)
        {
            // Observe worker errors even if the request has already returned. Only an in-time
            // waiter can see the captured exception; late outcomes are never published.
            return new(true, default, ExceptionDispatchInfo.Capture(ex));
        }
    }

    private void ReleaseRead(Task completed)
    {
        // The task has completed and the read stack has unwound; do not clear a newer owner.
        _ = completed.Exception;
        lock (ownerLock)
            if (ReferenceEquals(activeRead, completed))
                activeRead = null;
    }

    private readonly record struct ReadOutcome<T>(bool Started, T? Result, ExceptionDispatchInfo? Error);

    private sealed class ScanWait(TimeSpan budget, CancellationToken requester, IProgress<ScanProgress>? target)
        : IProgress<ScanProgress>
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private IProgress<ScanProgress>? progress = target;
        private int closed;

        private TimeSpan Elapsed => Stopwatch.GetElapsedTime(started);
        internal bool DeadlineReached => Elapsed >= budget;
        internal TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, (budget - Elapsed).Ticks));
        internal bool IsStopped() => requester.IsCancellationRequested || DeadlineReached || Volatile.Read(ref closed) != 0;

        internal void Close()
        {
            Volatile.Write(ref closed, 1);
            Interlocked.Exchange(ref progress, null);
        }

        public void Report(ScanProgress value)
        {
            // Only the owning worker calls the observer, with no queue. Closing prevents future
            // dispatch, but cannot revoke a callback that was already admitted.
            var observer = Volatile.Read(ref progress);
            if (observer is not null && !IsStopped())
                observer.Report(value);
        }

        internal ScanResult Stop(ScanStatus status, SkipReason reason)
        {
            Close();
            return new(status, [], ImmutableDictionary<SkipReason, int>.Empty.Add(reason, 1), new(0, 0, Elapsed), 0);
        }
    }

    public async Task<ScanRevalidation> RevalidateAsync(ScanRequest request, CleanItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
            return new(false, SkipReason.Cancelled);
        if (item.Kind == CandidateKind.InspectionOnly)
            return new(false, item.InspectionReason);
        if (item.Kind == CandidateKind.RecognizedDotnetIntermediate)
            return new(false, SkipReason.ArtifactProvenanceUnverified);

        var result = await ScanAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Status == ScanStatus.Cancelled)
            return new(false, SkipReason.Cancelled);
        if (result.Status != ScanStatus.Complete)
            return new(false, RevalidationOmission(result));

        return result.Items.Any(current => current.Kind == item.Kind && current.Rule.Id == item.Rule.Id
            && current.FullPath.Equals(item.FullPath, StringComparison.Ordinal)
            && current.Identity == item.Identity && current.Snapshot == item.Snapshot)
            ? new(true, null) : new(false, SkipReason.SnapshotChanged);
    }

    private static SkipReason RevalidationOmission(ScanResult result)
    {
        if (result.Status != ScanStatus.Refused)
            return SkipReason.IncompleteScan;
        if (result.Omissions.ContainsKey(SkipReason.SettingsUnavailable))
            return SkipReason.SettingsUnavailable;
        if (result.Omissions.ContainsKey(SkipReason.ProtectionUnavailable))
            return SkipReason.ProtectionUnavailable;
        return result.Omissions.Count == 1 ? result.Omissions.Keys.Single() : SkipReason.IncompleteScan;
    }
}

internal sealed record ScopedTraversal(EffectiveScanPolicy Policy, Action RequireCurrent,
    Func<ScanPath, WindowsNode, ScopedRootKey?> VerifyRoot, Action BeforeTraversal, Action BeforeEntryOpen);

internal sealed partial class ScanOperation(ScanRequest request, ScanProtectionContext? context, TimeProvider clock,
    Func<bool> isStopped, IProgress<ScanProgress> progress, ScopedTraversal? scoped = null, ManualTraversal? manual = null)
{
    private readonly long started = clock.GetTimestamp();
    private readonly List<CleanItem> items = [];
    private List<ScopedCandidateEvidence>? scopedEvidence;
    private ScopedRootKey? activeScopedRoot;
    private readonly List<ProjectFolderEvidence> projectFolders = [];
    private readonly Dictionary<SkipReason, int> omissions = [];
    private readonly HashSet<FileIdentity> published = [];
    private readonly HashSet<FileIdentity> traversedRoots = [];
    private ScanEnvironment environment = null!;
    private int visited;
    private int candidatesAccepted;
    private long bytes;
    private ScanStatus status = ScanStatus.Complete;
    private ScanCatalog catalog = null!;
    private ScanRule rule = null!;
    private ProtectionPolicy protection = null!;
    private ManualSearchRoot? activeManualRoot;
    private int manualRootIndex;
    private ImmutableArray<DetectionRule> customRules = [];
    private bool factoryEnabled = true;

    internal ImmutableArray<ProjectFolderObservation> ProjectFolders =>
        status is ScanStatus.Complete or ScanStatus.Partial ? [.. projectFolders.Select(evidence => evidence.Observation)] : [];

    internal ImmutableArray<ScopedCandidateEvidence> ScopedEvidence =>
        scopedEvidence is { } accepted ? [.. accepted] : [];

    internal ScanResult Run()
    {
        try
        {
            Checkpoint();
            environment = new(context, Checkpoint);
            var policy = scoped?.Policy ?? environment.LoadPolicy(request.Settings,
                manual?.Catalog is null ? request.Mode : null);
            catalog = policy.Catalog;
            rule = catalog.For(request.Mode);
            protection = policy.Protection;
            if (manual?.Catalog is { } detection)
            {
                var enabled = detection.ForMode(request.Mode);
                customRules = [.. enabled.Where(entry => !entry.IsFactory)];
                factoryEnabled = !policy.IsDisabled(request.Mode) && enabled.Any(entry =>
                    ReferenceEquals(entry.FactoryRuleForVerification, rule));
                if (!factoryEnabled && customRules.IsEmpty)
                    throw new ScanPolicyException(SkipReason.RuleDisabled);
            }
            if (manual is not null)
                RunManualRoots(manual, policy);
            else
                foreach (var path in ParseRoots().OrderBy(path => path.Parts.Length))
                {
                    Checkpoint();
                    ScanRoot(path);
                }
            Checkpoint();
        }
        catch (ScanPolicyException ex)
        {
            status = ScanStatus.Refused;
            Record(ex.Reason);
            if (ex.Detail is { } detail && detail != ex.Reason)
                Record(detail);
        }
        catch (StopScan ex)
        {
            // An interruption here may have prevented the final manual-root recheck.
            projectFolders.Clear();
            Record(ex.Reason);
            status = ex.Reason == SkipReason.Cancelled ? ScanStatus.Cancelled : ScanStatus.Partial;
        }

        if (manual is not null)
        {
            // Some roots may have lost their observations. Recompute rather than subtract
            // from a potentially saturated running estimate.
            bytes = 0;
            foreach (var item in items)
                bytes += Math.Min(item.EstimatedBytes, long.MaxValue - bytes);
        }
        var final = ProgressSnapshot();
        ReportProgress(final);
        if (projectFolders.Count != 0)
        {
            try
            {
                for (var index = projectFolders.Count - 1; index >= 0; index--)
                {
                    try { RecheckProjectFolder(projectFolders[index]); }
                    catch (ScanIoException ex)
                    {
                        projectFolders.RemoveAt(index);
                        Record(ex.Reason);
                        status = ScanStatus.Partial;
                    }
                }
            }
            catch (StopScan ex)
            {
                projectFolders.Clear();
                Record(ex.Reason);
                status = ex.Reason == SkipReason.Cancelled ? ScanStatus.Cancelled : ScanStatus.Partial;
            }
            final = ProgressSnapshot();
        }
        return new(status, [.. items], omissions.ToImmutableDictionary(), final, bytes);
    }

    private void RunManualRoots(ManualTraversal traversal, EffectiveScanPolicy policy)
    {
        if (!traversal.Policy.SameAs(policy))
            throw new ScanPolicyException(SkipReason.ProtectionUnavailable);
        foreach (var selection in traversal.Preview)
            if (selection.Omission is { } omission)
            {
                Record(omission);
                if (WindowsScanner.IsIncompleteSelection(omission))
                    status = ScanStatus.Partial;
            }

        var inspected = new List<ManualSegment>(traversal.Roots.Length);
        foreach (var root in traversal.Roots)
        {
            Checkpoint();
            activeManualRoot = root;
            manualRootIndex++;
            ReportProgress(ProgressSnapshot());
            var first = items.Count;
            var firstFolder = projectFolders.Count;
            var firstNpm = npmProbes.Count;
            ManualSegment Segment() => new(root, first, items.Count - first,
                firstFolder, projectFolders.Count - firstFolder, firstNpm, npmProbes.Count - firstNpm);
            try
            {
                if (ScanRoot(root.Target.Path))
                    inspected.Add(Segment());
            }
            catch (StopScan ex) when (ex.Reason is SkipReason.EntryLimit or SkipReason.CandidateLimit)
            {
                // Stop enumeration globally, but still validate observed roots within the
                // remaining time budget before publishing the partial result.
                inspected.Add(Segment());
                Record(ex.Reason);
                status = ScanStatus.Partial;
                break;
            }
        }
        RecheckManualRoots(inspected);
    }

    private IEnumerable<ScanPath> ParseRoots()
    {
        foreach (var root in request.Roots)
        {
            Checkpoint();
            if (!ScanPath.TryParse(root, allowVolume: false, out var path))
            {
                if (scoped is not null)
                    throw new ScopeStaleException();
                Record(SkipReason.InvalidRoot);
            }
            else
                yield return path;
        }
    }

    private bool ScanRoot(ScanPath path)
    {
        var firstItem = items.Count;
        var firstFolder = projectFolders.Count;
        var firstNpm = npmProbes.Count;
        try
        {
            using var source = OpenDistinctManualSource(activeManualRoot);
            using var chain = OpenScanRoot(path);
            var root = chain.Leaf;
            if (chain.Nodes.Any(n => traversedRoots.Contains(n.Identity)))
            {
                Record(SkipReason.DuplicateRoot);
                return true;
            }
            if (!CheckGitAncestors(chain, npmBranch: true))
                return true;

            using var git = OpenRootGit(root);
            traversedRoots.Add(root.Identity);
            scoped?.BeforeTraversal();
            if (request.Mode == CleanMode.General)
            {
                WalkTemporary(root);
            }
            else if (root.Name.Equals(catalog.IntermediateDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Record(SkipReason.MissingProjectContext);
                RecordNpmOmission(SkipReason.MissingProjectContext);
            }
            else
            {
                WalkDevelopment(root, git);
            }
            try
            {
                ScopedCheckpoint();
                root.GuardChain();
                ScopedCheckpoint();
                if (activeManualRoot is { } prepared)
                {
                    prepared.Target.Match(root, Checkpoint);
                    if (source is not null)
                        prepared.Source.Match(source.Leaf, Checkpoint);
                }
                else if (Native.ResolveVolume(path.Drive) != root.Identity.VolumeId)
                    throw new ScanIoException(SkipReason.ObjectChanged);
            }
            catch (ScanIoException) when (scoped is not null) { throw new ScopeStaleException(); }
            return true;
        }
        catch (ScanIoException ex)
        {
            if (activeManualRoot is not null)
            {
                for (var index = firstItem; index < items.Count; index++)
                    published.Remove(items[index].Identity);
                items.RemoveRange(firstItem, items.Count - firstItem);
                projectFolders.RemoveRange(firstFolder, projectFolders.Count - firstFolder);
                npmProbes.RemoveRange(firstNpm, npmProbes.Count - firstNpm);
                status = ScanStatus.Partial;
            }
            Record(ex.Reason);
            return false;
        }
        finally
        {
            activeScopedRoot = null;
        }
    }

    private readonly record struct ManualSegment(ManualSearchRoot Root, int Start, int Count, int FolderStart, int FolderCount,
        int NpmStart, int NpmCount);

    private void RecheckManualRoots(List<ManualSegment> inspected)
    {
        // Check roots again before publication, not just at the end of each turn. Work backwards
        // so removing a stale volume's rows cannot invalidate the remaining segment offsets.
        for (var index = inspected.Count - 1; index >= 0; index--)
        {
            Checkpoint();
            var segment = inspected[index];
            try
            {
                using var source = OpenDistinctManualSource(segment.Root);
                using var target = OpenManualAnchor(segment.Root.Target, request.Mode);
            }
            catch (ScanIoException ex)
            {
                items.RemoveRange(segment.Start, segment.Count);
                projectFolders.RemoveRange(segment.FolderStart, segment.FolderCount);
                npmProbes.RemoveRange(segment.NpmStart, segment.NpmCount);
                Record(ex.Reason);
                status = ScanStatus.Partial;
            }
        }
    }

    private NodeChain? OpenDistinctManualSource(ManualSearchRoot? root) =>
        root is not null && !ReferenceEquals(root.Source, root.Target)
            ? OpenManualAnchor(root.Source, root.SourceMode) : null;

    private NodeChain OpenManualAnchor(ManualRootAnchor anchor, CleanMode mode)
    {
        NodeChain? chain = null;
        try
        {
            chain = ManualRootAnchor.Open(environment, protection, anchor.Path, mode, Checkpoint, anchor.VolumeRoot);
            anchor.Match(chain.Leaf, Checkpoint);
            return chain;
        }
        catch (ScanIoException)
        {
            chain?.Dispose();
            throw new ScanIoException(SkipReason.ObjectChanged);
        }
        catch
        {
            chain?.Dispose();
            throw;
        }
    }

    private NodeChain OpenScanRoot(ScanPath path)
    {
        if (activeManualRoot is { } root)
            return OpenManualAnchor(root.Target, request.Mode);
        NodeChain? chain = null;
        try
        {
            chain = environment.OpenRoot(path, protection, [request.Mode]);
            activeScopedRoot = scoped?.VerifyRoot(path, chain.Leaf);
            return chain;
        }
        catch (ScanIoException) when (scoped is not null)
        {
            chain?.Dispose();
            throw new ScopeStaleException();
        }
        catch
        {
            chain?.Dispose();
            throw;
        }
    }

    private bool CheckGitAncestors(NodeChain chain, bool npmBranch = false, bool npmOnly = false)
    {
        foreach (var ancestor in chain.Nodes.Take(chain.Nodes.Count - 1))
        {
            try
            {
                Checkpoint();
                using var git = LocalGitIndex.Probe(ancestor);
                if (git is null)
                    continue;
            }
            catch (ScanIoException ex)
            {
                // A failed probe isn't evidence that metadata is absent.
                Omit(GitProbeReason(ex));
                return false;
            }
            Omit(SkipReason.GitUnverified);
            return false;
        }
        return true;

        void Omit(SkipReason reason)
        {
            if (!npmOnly)
                Record(reason);
            if (npmBranch || npmOnly)
                RecordNpmOmission(reason);
        }
    }

    private LocalGitIndex? OpenRootGit(WindowsNode root)
    {
        WindowsNode? metadata = null;
        try
        {
            ScopedCheckpoint();
            metadata = LocalGitIndex.Probe(root);
            if (metadata is null)
                return null;
            if (request.Mode == CleanMode.General || !metadata.Directory)
                throw new ScanIoException(SkipReason.GitUnverified);
            ScopedCheckpoint();
            var index = LocalGitIndex.Read(root, metadata, Checkpoint);
            metadata = null; // ownership transferred to index
            return index;
        }
        catch (ScanIoException ex) when (GitProbeReason(ex) != ex.Reason)
        {
            throw new ScanIoException(SkipReason.GitUnverified);
        }
        finally
        {
            metadata?.Dispose();
        }
    }

    private bool HasUnexpectedGit(WindowsNode directory, bool npmBranch = false)
    {
        try
        {
            Checkpoint();
            using var git = LocalGitIndex.Probe(directory);
            if (git is null)
                return false;
            Record(SkipReason.NestedRepository);
            if (npmBranch)
                RecordNpmOmission(SkipReason.NestedRepository);
        }
        catch (ScanIoException ex)
        {
            Record(GitProbeReason(ex));
            if (npmBranch)
                RecordNpmOmission(GitProbeReason(ex));
        }
        return true;
    }

    private static SkipReason GitProbeReason(ScanIoException error) =>
        error.Reason is SkipReason.TraversalCapacity or SkipReason.OplockUnavailable
            ? error.Reason : SkipReason.GitUnverified;

    private void WalkTemporary(WindowsNode directory, int depth = 0)
    {
        try
        {
            foreach (var entry in directory.Entries(Checkpoint))
            {
                AdvanceEntry();
                if (Excluded(directory, entry))
                    continue;
                try
                {
                    using var node = OpenObserved(directory, entry);
                    if (node.Directory)
                    {
                        if (!HasUnexpectedGit(node))
                        {
                            ConsiderCustom(node, depth + 1, null);
                            WalkTemporary(node, depth + 1);
                        }
                    }
                    else
                    {
                        if (factoryEnabled)
                            ConsiderTemporary(node);
                        ConsiderCustom(node, depth + 1, null);
                    }
                }
                catch (ScanIoException ex) { Record(ex.Reason); }
            }
        }
        catch (ScanIoException ex) { Record(ex.Reason); }
    }

    private void ConsiderTemporary(WindowsNode node)
    {
        if (TemporaryFileOmission(node, clock, catalog) is { } reason)
        {
            Record(reason);
            return;
        }
        // The extra check is to catch newly appeared repository boundaries, not to infer Git eligibility.
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            if (HasUnexpectedGit(parent))
                return;

        ScopedCheckpoint();
        node.RequireUnnamedStream();
        VerifyObservation(node);
        Publish(node, CandidateKind.StaleUserTemporaryFile, TemporarySnapshotOf(node, catalog), null);
    }

    private bool Excluded(WindowsNode directory, DirectoryEntry entry, bool npmBranch = false)
    {
        if (protection.CheckEntry(directory, entry, request.Mode) is not { } reason)
            return false;
        Record(reason);
        if (npmBranch && entry.Directory && reason != SkipReason.GitMetadata)
            RecordNpmOmission(reason);
        return true;
    }

    private WindowsNode OpenObserved(WindowsNode directory, DirectoryEntry entry)
    {
        ScopedCheckpoint();
        scoped?.BeforeEntryOpen();
        var node = directory.Open(entry.Name, entry.Id, exactName: true);
        if (node.Directory == entry.Directory && (manual?.Catalog is null || node.Initial.Attributes == entry.Attributes))
            return node;
        node.Dispose();
        throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private void VerifyObservation(WindowsNode node)
    {
        ScopedCheckpoint();
        node.GuardChain();
        ScopedCheckpoint();
        if (node.ReadStamp() != node.Initial)
            throw new ScanIoException(SkipReason.ObjectChanged);
        ScopedCheckpoint();
        if (Native.ResolveVolume(node.FullPath[..3]) != node.Identity.VolumeId)
            throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private void Record(SkipReason reason)
    {
        if (buildOmissions is { } supplemental)
        {
            supplemental[reason] = supplemental.GetValueOrDefault(reason) + 1;
            return;
        }
        omissions[reason] = omissions.GetValueOrDefault(reason) + 1;
        if (status == ScanStatus.Complete && reason is SkipReason.AccessDenied or SkipReason.ObjectChanged
            or SkipReason.ObjectUnavailable or SkipReason.GitUnverified or SkipReason.TraversalCapacity
            or SkipReason.OplockUnavailable)
            status = ScanStatus.Partial;
    }

    private void Checkpoint()
    {
        if (isStopped())
            throw new StopScan(SkipReason.Cancelled);
        scoped?.RequireCurrent();
        if (clock.GetElapsedTime(started) >= request.Limits.MaxElapsed)
            throw new StopScan(SkipReason.ElapsedLimit);
    }

    private void ScopedCheckpoint()
    {
        if (scoped is not null || manual is not null)
            Checkpoint();
    }

    private void AdvanceEntry()
    {
        Checkpoint();
        if (visited >= request.Limits.MaxEntries)
            throw new StopScan(SkipReason.EntryLimit);
        visited++;
        if ((visited & 63) == 0)
            ReportProgress(ProgressSnapshot());
    }

    private void Publish(WindowsNode node, CandidateKind kind, string snapshot, SkipReason? inspectionReason,
        ScanRule? observedRule = null)
    {
        Checkpoint();
        if (published.Contains(node.Identity))
        {
            Record(SkipReason.DuplicateObject);
            return;
        }
        if (candidatesAccepted >= request.Limits.MaxCandidates)
            throw new StopScan(SkipReason.CandidateLimit);
        candidatesAccepted++;
        published.Add(node.Identity);
        var size = node.Directory ? 0 : node.Initial.Size;
        var item = new CleanItem(node.FullPath, observedRule ?? rule, kind, node.Identity, size,
            node.Initial.LastWriteUtc, snapshot, inspectionReason, node.Directory);
        items.Add(item);
        if (activeScopedRoot is { } root)
            (scopedEvidence ??= []).Add(new(root, item));
        bytes = size > long.MaxValue - bytes ? long.MaxValue : bytes + size;
        if (scoped is null)
            ReportProgress(ProgressSnapshot());
    }

    private void ReportProgress(ScanProgress snapshot)
    {
        if (manual is not null)
            manual.Report(new(snapshot, activeManualRoot?.Label, manualRootIndex, manual.Roots.Length));
        else
            progress.Report(scoped is null ? snapshot : snapshot with { CandidatesFound = 0 });
    }

    private ScanProgress ProgressSnapshot() => new(visited, items.Count, clock.GetElapsedTime(started));

    private sealed class StopScan(SkipReason reason) : Exception
    {
        internal SkipReason Reason { get; } = reason;
    }
}

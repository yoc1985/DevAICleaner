using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using DevAICleaner.Core;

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

internal sealed record ScopedTraversal(EffectiveScanPolicy Policy, Action RequireCurrent, Action<ScanPath, WindowsNode> VerifyRoot,
    Action BeforeTraversal, Action BeforeEntryOpen);

internal sealed partial class ScanOperation(ScanRequest request, ScanProtectionContext? context, TimeProvider clock,
    Func<bool> isStopped, IProgress<ScanProgress> progress, ScopedTraversal? scoped = null)
{
    private readonly long started = clock.GetTimestamp();
    private readonly List<CleanItem> items = [];
    private readonly Dictionary<SkipReason, int> omissions = [];
    private readonly HashSet<FileIdentity> published = [];
    private readonly HashSet<FileIdentity> traversedRoots = [];
    private ScanEnvironment environment = null!;
    private int visited;
    private long bytes;
    private ScanStatus status = ScanStatus.Complete;
    private ScanCatalog catalog = null!;
    private ScanRule rule = null!;
    private ProtectionPolicy protection = null!;

    internal ScanResult Run()
    {
        try
        {
            Checkpoint();
            environment = new(context, Checkpoint);
            var policy = scoped?.Policy ?? environment.LoadPolicy(request.Settings, request.Mode);
            catalog = policy.Catalog;
            rule = catalog.For(request.Mode);
            protection = policy.Protection;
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
            Record(ex.Reason);
            status = ex.Reason == SkipReason.Cancelled ? ScanStatus.Cancelled : ScanStatus.Partial;
        }

        var final = ProgressSnapshot();
        ReportProgress(final);
        return new(status, [.. items], omissions.ToImmutableDictionary(), final, bytes);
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

    private void ScanRoot(ScanPath path)
    {
        try
        {
            using var chain = OpenScanRoot(path);
            var root = chain.Leaf;
            if (chain.Nodes.Any(n => traversedRoots.Contains(n.Identity)))
            {
                Record(SkipReason.DuplicateRoot);
                return;
            }
            if (!CheckGitAncestors(chain))
                return;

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
                if (Native.ResolveVolume(path.Drive) != root.Identity.VolumeId)
                    throw new ScanIoException(SkipReason.ObjectChanged);
            }
            catch (ScanIoException) when (scoped is not null) { throw new ScopeStaleException(); }
        }
        catch (ScanIoException ex)
        {
            Record(ex.Reason);
        }
    }

    private NodeChain OpenScanRoot(ScanPath path)
    {
        NodeChain? chain = null;
        try
        {
            chain = environment.OpenRoot(path, protection, [request.Mode]);
            scoped?.VerifyRoot(path, chain.Leaf);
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

    private bool CheckGitAncestors(NodeChain chain)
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
                Record(GitProbeReason(ex));
                return false;
            }
            Record(SkipReason.GitUnverified);
            return false;
        }
        return true;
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

    private bool HasUnexpectedGit(WindowsNode directory)
    {
        try
        {
            Checkpoint();
            using var git = LocalGitIndex.Probe(directory);
            if (git is null)
                return false;
            Record(SkipReason.NestedRepository);
        }
        catch (ScanIoException ex)
        {
            Record(GitProbeReason(ex));
        }
        return true;
    }

    private static SkipReason GitProbeReason(ScanIoException error) =>
        error.Reason is SkipReason.TraversalCapacity or SkipReason.OplockUnavailable
            ? error.Reason : SkipReason.GitUnverified;

    private void WalkTemporary(WindowsNode directory)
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
                            WalkTemporary(node);
                    }
                    else
                    {
                        ConsiderTemporary(node);
                    }
                }
                catch (ScanIoException ex) { Record(ex.Reason); }
            }
        }
        catch (ScanIoException ex) { Record(ex.Reason); }
    }

    private void ConsiderTemporary(WindowsNode node)
    {
        var stamp = node.Initial;
        if (stamp.Links != 1 || (stamp.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
        {
            Record(SkipReason.UnsafeFile);
            return;
        }
        if (ScanPolicy.TemporaryFile(node.Name, stamp.LastWriteUtc, clock.GetUtcNow(), catalog) is { } reason)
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
        Publish(node, CandidateKind.StaleUserTemporaryFile, SnapshotOf(node, extra: null), null);
    }

    private bool Excluded(WindowsNode directory, DirectoryEntry entry)
    {
        if (protection.CheckEntry(directory, entry, request.Mode) is not { } reason)
            return false;
        Record(reason);
        return true;
    }

    private WindowsNode OpenObserved(WindowsNode directory, DirectoryEntry entry)
    {
        ScopedCheckpoint();
        scoped?.BeforeEntryOpen();
        var node = directory.Open(entry.Name, entry.Id, exactName: true);
        if (node.Directory == entry.Directory)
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
        if (scoped is not null)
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

    private void Publish(WindowsNode node, CandidateKind kind, string snapshot, SkipReason? inspectionReason)
    {
        Checkpoint();
        if (published.Contains(node.Identity))
        {
            Record(SkipReason.DuplicateObject);
            return;
        }
        if (items.Count >= request.Limits.MaxCandidates)
            throw new StopScan(SkipReason.CandidateLimit);
        published.Add(node.Identity);
        items.Add(new(node.FullPath, rule, kind, node.Identity, node.Initial.Size,
            node.Initial.LastWriteUtc, snapshot, inspectionReason));
        bytes = node.Initial.Size > long.MaxValue - bytes ? long.MaxValue : bytes + node.Initial.Size;
        if (scoped is null)
            progress.Report(ProgressSnapshot());
    }

    private void ReportProgress(ScanProgress snapshot) =>
        progress.Report(scoped is null ? snapshot : snapshot with { CandidatesFound = 0 });

    private ScanProgress ProgressSnapshot() => new(visited, items.Count, clock.GetElapsedTime(started));

    private sealed class StopScan(SkipReason reason) : Exception
    {
        internal SkipReason Reason { get; } = reason;
    }
}

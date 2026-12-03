using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Text.Json;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

public sealed class WindowsScanner : IReadOnlyScanner
{
    private readonly ScanProtectionContext? context;
    private readonly TimeProvider clock;
    private readonly object ownerLock = new();
    private Task<ReadOutcome>? activeRead;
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
        if (cancellationToken.IsCancellationRequested)
            return wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled);

        Task<ReadOutcome> read;
        lock (ownerLock)
        {
            if (activeRead is { IsCompleted: false })
                return wait.Stop(ScanStatus.Refused, SkipReason.ScanBusy);

            read = Task.Run(() => RunRead(request, wait));
            activeRead = read;
            _ = read.ContinueWith(ReleaseRead, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // WaitAsync governs the caller, not the actual read. Only completion relinquishes the slot.
        ReadOutcome outcome;
        try
        {
            outcome = await read.WaitAsync(wait.Remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return cancellationToken.IsCancellationRequested
                ? wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled)
                : wait.Stop(ScanStatus.Partial, SkipReason.ElapsedLimit);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled);
        }
        finally
        {
            wait.Close();
        }
        if (cancellationToken.IsCancellationRequested)
            return wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled);
        if (wait.DeadlineReached)
            return wait.Stop(ScanStatus.Partial, SkipReason.ElapsedLimit);
        outcome.Error?.Throw();
        return outcome.Result!;
    }

    private ReadOutcome RunRead(ScanRequest request, ScanWait wait)
    {
        try
        {
            if (wait.IsStopped())
                return new(wait.Interruption(), null);
            var result = testRead is { } read
                ? read(request, wait.IsStopped, wait)
                : new ScanOperation(request, context, clock, wait.IsStopped, wait).Run();
            return new(result, null);
        }
        catch (Exception ex)
        {
            // Observe worker errors even if the request has already returned. Only an in-time
            // waiter can see the captured exception; late outcomes are never published.
            return new(null, ExceptionDispatchInfo.Capture(ex));
        }
    }

    private void ReleaseRead(Task<ReadOutcome> completed)
    {
        // The task has completed and the read stack has unwound; do not clear a newer owner.
        _ = completed.Exception;
        lock (ownerLock)
            if (ReferenceEquals(activeRead, completed))
                activeRead = null;
    }

    private readonly record struct ReadOutcome(ScanResult? Result, ExceptionDispatchInfo? Error);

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

        internal ScanResult Interruption() => requester.IsCancellationRequested
            ? Stop(ScanStatus.Cancelled, SkipReason.Cancelled)
            : Stop(ScanStatus.Partial, SkipReason.ElapsedLimit);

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

internal sealed partial class ScanOperation(ScanRequest request, ScanProtectionContext? context, TimeProvider clock,
    Func<bool> isStopped, IProgress<ScanProgress> progress)
{
    private readonly long started = clock.GetTimestamp();
    private readonly List<CleanItem> items = [];
    private readonly Dictionary<SkipReason, int> omissions = [];
    private readonly HashSet<FileIdentity> published = [];
    private readonly HashSet<FileIdentity> traversedRoots = [];
    private readonly Dictionary<string, Guid> volumes = new(StringComparer.OrdinalIgnoreCase);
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
            if (Configure())
            {
                foreach (var path in ParseRoots().OrderBy(path => path.Parts.Length))
                {
                    Checkpoint();
                    ScanRoot(path);
                }
                Checkpoint();
            }
        }
        catch (StopScan ex)
        {
            Record(ex.Reason);
            status = ex.Reason == SkipReason.Cancelled ? ScanStatus.Cancelled : ScanStatus.Partial;
        }

        var final = ProgressSnapshot();
        progress.Report(final);
        return new(status, [.. items], omissions.ToImmutableDictionary(), final, bytes);
    }

    private bool Configure()
    {
        if (!OperatingSystem.IsWindows())
            return Refuse(SkipReason.UnsupportedVolume);

        try
        {
            catalog = ScanCatalog.Factory;
            rule = catalog.For(request.Mode);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return Refuse(SkipReason.CatalogUnavailable);
        }

        ScanProtectionContext host;
        try { host = context ?? ScanProtectionContext.Resolve(Checkpoint); }
        catch (Exception ex) when (ex is ScanIoException or ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return Refuse(SkipReason.ProtectionUnavailable, IoReason(ex));
        }

        ScanSettings stored;
        try { stored = LoadSettings(host.SettingsFile); }
        catch (Exception ex) when (ex is ScanIoException or JsonException)
        {
            return Refuse(SkipReason.SettingsUnavailable, IoReason(ex));
        }

        var supplied = request.Settings ?? ScanSettings.Default;
        if (stored.DisabledRuleIds.Contains(rule.Id) || supplied.DisabledRuleIds.Contains(rule.Id))
            return Refuse(SkipReason.RuleDisabled);
        try
        {
            protection = new(host, stored.ProtectedPaths.Concat(supplied.ProtectedPaths), ResolveVolume, Checkpoint);
        }
        catch (ScanIoException ex)
        {
            return Refuse(SkipReason.ProtectionUnavailable, ex.Reason);
        }
        return true;
    }

    private ScanSettings LoadSettings(ScanPath? path)
    {
        if (path is not { } settings)
            return ScanSettings.Default;
        try
        {
            using var file = NodeChain.Open(settings, ResolveVolume(settings.Drive), Checkpoint);
            var raw = file.Leaf.ReadStableBytes(65_536, Checkpoint);
            var json = raw.AsSpan();
            if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                json = json[3..];
            return ScanSettings.Parse(json);
        }
        catch (ScanIoException ex) when (ex.NotFound)
        {
            return ScanSettings.Default;
        }
    }

    private Guid ResolveVolume(string drive)
    {
        Checkpoint();
        if (!volumes.TryGetValue(drive, out var volume))
            volumes.Add(drive, volume = Native.ResolveVolume(drive));
        return volume;
    }

    private IEnumerable<ScanPath> ParseRoots()
    {
        foreach (var root in request.Roots)
        {
            Checkpoint();
            if (!ScanPath.TryParse(root, allowVolume: false, out var path))
                Record(SkipReason.InvalidRoot);
            else
                yield return path;
        }
    }

    private void ScanRoot(ScanPath path)
    {
        try
        {
            var volume = ResolveVolume(path.Drive);
            if (protection.CheckRoot(new(volume, path.Parts), request.Mode) is { } rejected)
            {
                Record(rejected);
                return;
            }

            using var chain = NodeChain.Open(path, volume, Checkpoint);
            var root = chain.Leaf;
            if (!root.Directory)
            {
                Record(SkipReason.InvalidRoot);
                return;
            }
            if (chain.Nodes.Any(node => protection.IsHiddenScanComponent(node, request.Mode)))
            {
                Record(SkipReason.UnsafeFile);
                return;
            }
            if (protection.CheckRoot(new(volume, root.FullPath[3..].Split('\\')), request.Mode) is { } resolvedRejected)
            {
                Record(resolvedRejected);
                return;
            }
            if (chain.Nodes.Any(n => traversedRoots.Contains(n.Identity)))
            {
                Record(SkipReason.DuplicateRoot);
                return;
            }
            if (!CheckGitAncestors(chain))
                return;

            using var git = OpenRootGit(root);
            traversedRoots.Add(root.Identity);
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
            root.GuardChain();
            if (Native.ResolveVolume(path.Drive) != volume)
                Record(SkipReason.ObjectChanged);
        }
        catch (ScanIoException ex)
        {
            Record(ex.Reason);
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
            metadata = LocalGitIndex.Probe(root);
            if (metadata is null)
                return null;
            if (request.Mode == CleanMode.General || !metadata.Directory)
                throw new ScanIoException(SkipReason.GitUnverified);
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

    private static WindowsNode OpenObserved(WindowsNode directory, DirectoryEntry entry)
    {
        var node = directory.Open(entry.Name, entry.Id, exactName: true);
        if (node.Directory == entry.Directory)
            return node;
        node.Dispose();
        throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private static void VerifyObservation(WindowsNode node)
    {
        node.GuardChain();
        if (node.ReadStamp() != node.Initial)
            throw new ScanIoException(SkipReason.ObjectChanged);
        if (Native.ResolveVolume(node.FullPath[..3]) != node.Identity.VolumeId)
            throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private static SkipReason? IoReason(Exception exception) => exception switch
    {
        ScanIoException io => io.Reason,
        UnauthorizedAccessException or SecurityException => SkipReason.AccessDenied,
        IOException => SkipReason.ObjectUnavailable,
        _ => null
    };

    private bool Refuse(SkipReason reason, SkipReason? cause = null)
    {
        status = ScanStatus.Refused;
        Record(reason);
        if (cause is { } detail && detail != reason)
            Record(detail);
        return false;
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
        if (clock.GetElapsedTime(started) >= request.Limits.MaxElapsed)
            throw new StopScan(SkipReason.ElapsedLimit);
    }

    private void AdvanceEntry()
    {
        Checkpoint();
        if (visited >= request.Limits.MaxEntries)
            throw new StopScan(SkipReason.EntryLimit);
        visited++;
        if ((visited & 63) == 0)
            progress.Report(ProgressSnapshot());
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
        progress.Report(ProgressSnapshot());
    }

    private ScanProgress ProgressSnapshot() => new(visited, items.Count, clock.GetElapsedTime(started));

    private sealed class StopScan(SkipReason reason) : Exception
    {
        internal SkipReason Reason { get; } = reason;
    }
}

using System.Collections.Immutable;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

/// <summary>A trusted local host's root selection and the modes allowed for that root.</summary>
public readonly record struct ScanScopeSelection(string Path, ImmutableArray<CleanMode> Modes);

/// <summary>Local outcomes. Only Success permits use of a binding or returned scan.</summary>
public enum ScanScopeStatus
{
    Refused,
    Success,
    Stale,
    Busy,
    Cancelled,
    TimeBudgetExceeded
}

public readonly record struct ScanScopeBindResult(ScanScopeStatus Status, WindowsScanScope? Scope);
public readonly record struct ScopedScanResult(ScanScopeStatus Status, ScanResult? Scan);

// Reference identity only. It never keeps the binding, scanner, or a native handle alive.
internal sealed class ScopedRootKey;
internal sealed record ScopedCandidateEvidence(ScopedRootKey Root, CleanItem Item);
internal readonly record struct ScopedScanEvidenceResult(ScopedScanResult Result,
    ImmutableArray<ScopedCandidateEvidence> Evidence);

/// <summary>
/// Opaque, in-process read authority issued by one WindowsScanner. Never serialize it.
/// The host must dispose it on retirement (including expiry); disposal is idempotent.
/// </summary>
/// <remarks>
/// Each selected fixed-NTFS directory retains one read handle without delete or write sharing.
/// This pins the directory object, not its contents, and may prevent its rename or removal.
/// Checks do not provide a filesystem transaction or a persistent object identifier.
/// Revocation and expiry stop work at cooperative checkpoints; they cannot interrupt I/O
/// already admitted. The scanner owns the read slot until that work exits.
/// </remarks>
public abstract class WindowsScanScope : IDisposable
{
    private protected WindowsScanScope() { }
    public abstract void Dispose();
}

internal enum ScopeReadStage { BeforeBindingReturn, BeforeValidation, BeforeTraversal, BeforeEntryOpen, BeforePublicationCheck }
internal sealed record ScopeReadProbe(Action<ScopeReadStage> Observe, Func<FileIdentity, FileIdentity>? TraversalIdentity = null);
internal sealed class ScopeStaleException : Exception;

public sealed partial class WindowsScanner
{
    private readonly ScopeReadProbe? scopeProbe;
    private static readonly TimeSpan ScopeCheckBudget = TimeSpan.FromSeconds(5);

    /// <summary>Maximum age of an in-process scope, measured from binding.</summary>
    public static TimeSpan ScopeLifetime { get; } = TimeSpan.FromMinutes(45);

    internal WindowsScanner(ScanProtectionContext context, TimeProvider clock, ScopeReadProbe? scopeProbe)
        : this(context, clock) => this.scopeProbe = scopeProbe;

    /// <summary>
    /// Binds 1–128 explicitly selected local directories without directory enumeration. Positions
    /// in this list are the local root indices for ScanScopedAsync. The host owns the returned scope.
    /// Bind and validation use a five-second maximum caller wait (optionally shorter).
    /// </summary>
    public Task<ScanScopeBindResult> BindScopeAsync(IReadOnlyList<ScanScopeSelection> roots,
        ScanSettings? sessionSettings = null, TimeSpan? timeBudget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var wait = ScopeWait(timeBudget, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new ScanScopeBindResult(ScanScopeStatus.Cancelled, null));
        if (roots.Count is < 1 or > 128)
            return Task.FromResult(new ScanScopeBindResult(ScanScopeStatus.Refused, null));

        var selections = ImmutableArray.CreateBuilder<(ScanPath Path, ImmutableArray<CleanMode> Modes)>(roots.Count);
        for (var index = 0; index < selections.Capacity; index++)
        {
            var selection = roots[index];
            if (!ScanPath.TryParse(selection.Path, allowVolume: false, out var path) ||
                selection.Modes.IsDefaultOrEmpty || selection.Modes.Length > 2 ||
                selection.Modes.Any(mode => !Enum.IsDefined(mode)) ||
                selection.Modes.Distinct().Count() != selection.Modes.Length)
                return Task.FromResult(new ScanScopeBindResult(ScanScopeStatus.Refused, null));
            selections.Add((path, selection.Modes));
        }

        return ReadAsync(wait, cancellationToken, () => Bind(selections.MoveToImmutable(), sessionSettings, wait),
            stop => new(ScopeStop(stop), null), discard: late => late.Scope?.Dispose());
    }

    /// <summary>
    /// Reopens every grant root and recomputes policy without directory enumeration. Supply the
    /// host's current session settings, not the snapshot at bind. On any non-success do not use
    /// cached results. This is a point-in-time check, not a filesystem transaction.
    /// </summary>
    public Task<ScanScopeStatus> ValidateScopeAsync(WindowsScanScope scope, ScanSettings? sessionSettings = null,
        TimeSpan? timeBudget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var wait = ScopeWait(timeBudget, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(ScanScopeStatus.Cancelled);
        if (!Owns(scope, out var bound))
            return Task.FromResult(ScanScopeStatus.Stale);

        return ReadAsync(wait, cancellationToken, () => WithCurrentScope(bound, () =>
        {
            scopeProbe?.Observe(ScopeReadStage.BeforeValidation);
            CheckScope(bound, sessionSettings, wait);
            return ScanScopeStatus.Success;
        }, ScanScopeStatus.Stale), ScopeStop);
    }

    /// <summary>
    /// Inspects only the requested bound root indices in an allowed mode. A successful response may
    /// contain a ScanStatus.Partial scan; other outcomes never carry a scan. Progress reports visited
    /// counts only, never candidate counts. All scan data remains local to the host.
    /// </summary>
    public Task<ScopedScanResult> ScanScopedAsync(WindowsScanScope scope, CleanMode mode,
        IReadOnlyList<int> rootIndices, ScanSettings? sessionSettings = null, ScanLimits? limits = null,
        CancellationToken cancellationToken = default, IProgress<ScanProgress>? progress = null) =>
        ScanScopedCoreAsync(scope, mode, rootIndices, sessionSettings, limits, cancellationToken, progress, null);

    private Task<ScopedScanResult> ScanScopedCoreAsync(WindowsScanScope scope, CleanMode mode,
        IReadOnlyList<int> rootIndices, ScanSettings? sessionSettings, ScanLimits? limits,
        CancellationToken cancellationToken, IProgress<ScanProgress>? progress, ScopeEvidenceCapture? capture)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(rootIndices);
        limits ??= ScanLimits.Default;
        var wait = new ScanWait(limits.MaxElapsed, cancellationToken, progress);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new ScopedScanResult(ScanScopeStatus.Cancelled, null));
        if (!Owns(scope, out var bound))
            return Task.FromResult(new ScopedScanResult(ScanScopeStatus.Stale, null));
        if (!Enum.IsDefined(mode) || rootIndices.Count < 1 || rootIndices.Count > bound.Roots.Length)
            return Task.FromResult(new ScopedScanResult(ScanScopeStatus.Refused, null));

        var selected = new Dictionary<string, BoundRoot>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < rootIndices.Count; index++)
        {
            var rootIndex = rootIndices[index];
            if ((uint)rootIndex >= (uint)bound.Roots.Length)
                return Task.FromResult(new ScopedScanResult(ScanScopeStatus.Refused, null));
            var root = bound.Roots[rootIndex];
            if (!root.Modes.Contains(mode) || !selected.TryAdd(root.Path.Value, root))
                return Task.FromResult(new ScopedScanResult(ScanScopeStatus.Refused, null));
        }

        var request = new ScanRequest(mode, selected.Keys, sessionSettings, limits);
        return ReadAsync(wait, cancellationToken, () => WithCurrentScope(bound, () =>
        {
            var policy = CheckScope(bound, sessionSettings, wait);
            var traversal = new ScopedTraversal(policy, bound.RequireCurrent,
                (path, opened) =>
                {
                    var root = selected[path.Value];
                    MatchRoot(bound, root, opened, wait, scopeProbe?.TraversalIdentity);
                    return capture is null ? null : root.EvidenceKey;
                },
                () =>
                {
                    Checkpoint(wait, bound);
                    scopeProbe?.Observe(ScopeReadStage.BeforeTraversal);
                }, () => scopeProbe?.Observe(ScopeReadStage.BeforeEntryOpen));
            var operation = new ScanOperation(request, context, clock, wait.IsStopped, wait, traversal);
            var scan = operation.Run();
            if (scan.Status == ScanStatus.Cancelled)
                return new ScopedScanResult(ScanScopeStatus.Cancelled, null);
            if (scan.Omissions.ContainsKey(SkipReason.ElapsedLimit))
                return new ScopedScanResult(ScanScopeStatus.TimeBudgetExceeded, null);
            scopeProbe?.Observe(ScopeReadStage.BeforePublicationCheck);
            CheckScope(bound, sessionSettings, wait);
            if (capture is not null && scan.Status == ScanStatus.Complete)
            {
                var accepted = operation.ScopedEvidence;
                if (accepted.Length == scan.Items.Length)
                    capture.Items = accepted;
            }
            return new ScopedScanResult(ScanScopeStatus.Success, scan);
        }, new ScopedScanResult(ScanScopeStatus.Stale, null)), stop => new(ScopeStop(stop), null));
    }

    internal async Task<ScopedScanEvidenceResult> ScanScopedWithEvidenceAsync(WindowsScanScope scope, CleanMode mode,
        IReadOnlyList<int> rootIndices, ScanSettings? sessionSettings = null, ScanLimits? limits = null,
        CancellationToken cancellationToken = default, IProgress<ScanProgress>? progress = null)
    {
        var capture = new ScopeEvidenceCapture();
        var result = await ScanScopedCoreAsync(scope, mode, rootIndices, sessionSettings, limits, cancellationToken,
            progress, capture).ConfigureAwait(false);
        // The native read may finish after the caller was stopped. Never expose a late capture.
        return new(result, result is { Status: ScanScopeStatus.Success, Scan.Status: ScanStatus.Complete }
            ? capture.Items : []);
    }

    // Recognition is not a new scope validation, proof of ancestry, or authorization to mutate.
    internal bool ScopeIssuedEvidenceRoot(WindowsScanScope scope, ScopedRootKey key) =>
        Owns(scope, out var bound) && bound.IsCurrent
        && bound.Roots.Any(root => ReferenceEquals(root.EvidenceKey, key));

    // The slot is from the original bind order. This does not revalidate policy or ancestry.
    internal ScopedRootKey? ReadBoundRootKey(WindowsScanScope scope, int rootIndex) =>
        Owns(scope, out var bound) && bound.IsCurrent && (uint)rootIndex < (uint)bound.Roots.Length
            ? bound.Roots[rootIndex].EvidenceKey
            : null;

    private sealed class ScopeEvidenceCapture
    {
        internal ImmutableArray<ScopedCandidateEvidence> Items = [];
    }

    private ScanScopeBindResult Bind(ImmutableArray<(ScanPath Path, ImmutableArray<CleanMode> Modes)> selections,
        ScanSettings? settings, ScanWait wait)
    {
        var roots = ImmutableArray.CreateBuilder<BoundRoot>(selections.Length);
        var identities = new HashSet<FileIdentity>();
        void CheckBind() => Checkpoint(wait);
        var env = new ScanEnvironment(context, CheckBind, scoped: true);
        try
        {
            Checkpoint(wait);
            var policy = env.LoadPolicy(settings);
            foreach (var selection in selections)
            {
                if (selection.Modes.Any(policy.IsDisabled))
                    return new(ScanScopeStatus.Refused, null);
                using var chain = env.OpenRoot(selection.Path, policy.Protection, selection.Modes);
                CheckBind();
                chain.Leaf.GuardChain();
                CheckBind();
                if (Native.ResolveVolume(selection.Path.Drive) != chain.Leaf.Identity.VolumeId ||
                    !identities.Add(chain.Leaf.ReadLiveAnchor(CheckBind)))
                    return new(ScanScopeStatus.Refused, null);
                roots.Add(new(selection.Path, selection.Modes, chain.RetainLeaf()));
            }
            scopeProbe?.Observe(ScopeReadStage.BeforeBindingReturn);
            Checkpoint(wait);
            var issued = clock.GetTimestamp();
            var scope = new BoundScope(this, policy, roots.MoveToImmutable(), issued);
            try
            {
                CheckScope(scope, settings, wait);
                return new(ScanScopeStatus.Success, scope);
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is ScanIoException or ScanPolicyException or ScopeStaleException)
        {
            return new(ScanScopeStatus.Refused, null);
        }
        finally
        {
            // MoveToImmutable empties the builder on transfer. Every failed attempt closes its pins.
            foreach (var root in roots)
                root.Anchor.Dispose();
        }
    }

    private EffectiveScanPolicy CheckScope(BoundScope scope, ScanSettings? settings, ScanWait wait)
    {
        void CheckCurrent() => Checkpoint(wait, scope);
        CheckCurrent();
        var env = new ScanEnvironment(context, CheckCurrent, scoped: true);
        var current = env.LoadPolicy(settings);
        CheckCurrent();
        if (!scope.Policy.SameAs(current))
            throw new ScopeStaleException();
        foreach (var bound in scope.Roots)
        {
            using var chain = env.OpenRoot(bound.Path, current.Protection, bound.Modes);
            MatchRoot(scope, bound, chain.Leaf, wait);
        }
        CheckCurrent();
        return current;
    }

    private static void MatchRoot(BoundScope scope, BoundRoot bound, WindowsNode opened, ScanWait wait,
        Func<FileIdentity, FileIdentity>? traversalIdentity = null)
    {
        void CheckCurrent() => Checkpoint(wait, scope);
        CheckCurrent();
        opened.GuardChain();
        var identity = traversalIdentity?.Invoke(opened.Identity) ?? opened.Identity;
        if (identity != bound.Anchor.ReadLiveAnchor(CheckCurrent) ||
            !opened.FinalPath.Equals(bound.Anchor.FinalPath, StringComparison.Ordinal))
            throw new ScopeStaleException();
        CheckCurrent();
        if (Native.ResolveVolume(bound.Path.Drive) != identity.VolumeId)
            throw new ScopeStaleException();
        CheckCurrent(); // Disposal marks the scope stale before closing any anchor.
    }

    private static T WithCurrentScope<T>(BoundScope scope, Func<T> operation, T stale)
    {
        try
        {
            scope.RequireCurrent();
            return operation();
        }
        catch (Exception ex) when (ex is ScanPolicyException or ScanIoException or ScopeStaleException ||
            ex is ObjectDisposedException && scope.IsDisposed)
        {
            scope.Dispose();
            return stale;
        }
    }

    private bool Owns(WindowsScanScope scope, out BoundScope bound)
    {
        bound = (scope as BoundScope)!;
        return bound is not null && ReferenceEquals(bound.Owner, this);
    }

    private static ScanWait ScopeWait(TimeSpan? timeBudget, CancellationToken token)
    {
        var budget = timeBudget ?? ScopeCheckBudget;
        if (budget <= TimeSpan.Zero || budget > ScopeCheckBudget)
            throw new ArgumentOutOfRangeException(nameof(timeBudget));
        return new ScanWait(budget, token, null);
    }

    private static void Checkpoint(ScanWait wait, BoundScope? scope = null)
    {
        // ReadAsync maps cancellation/deadline separately, even if a worker observes them first.
        if (wait.IsStopped())
            throw new OperationCanceledException();
        scope?.RequireCurrent();
    }

    private static ScanScopeStatus ScopeStop(ReadStop stop) => stop switch
    {
        ReadStop.Busy => ScanScopeStatus.Busy,
        ReadStop.Cancelled => ScanScopeStatus.Cancelled,
        _ => ScanScopeStatus.TimeBudgetExceeded
    };

    private sealed record BoundRoot(ScanPath Path, ImmutableArray<CleanMode> Modes, WindowsNode Anchor)
    {
        internal ScopedRootKey EvidenceKey { get; } = new();
    }

    private sealed class BoundScope(WindowsScanner owner, EffectiveScanPolicy policy, ImmutableArray<BoundRoot> roots,
        long issued)
        : WindowsScanScope
    {
        private int disposed;

        internal WindowsScanner Owner { get; } = owner;
        internal EffectiveScanPolicy Policy { get; } = policy;
        internal ImmutableArray<BoundRoot> Roots { get; } = roots;
        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
        internal bool IsCurrent => !IsDisposed && Owner.clock.GetElapsedTime(issued) < ScopeLifetime;

        internal void RequireCurrent()
        {
            if (!IsCurrent)
                throw new ScopeStaleException();
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            foreach (var root in Roots)
                root.Anchor.Dispose();
        }
    }
}

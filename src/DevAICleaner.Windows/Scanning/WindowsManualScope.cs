using System.Collections.Immutable;
using System.Security;
using DevAICleaner.Core;
using DevAICleaner.Core.ManualSelection;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

/// <summary>Opaque snapshot of a local inspection selection. Contains no authority or retained handles.</summary>
public abstract class ManualScanPlan
{
    private protected ManualScanPlan() { }
}

public sealed record ManualScanPreparation(ScanStatus Status, ImmutableArray<ManualRootSelection> Roots,
    ManualScanPlan? Plan, SkipReason? Failure = null);

public sealed partial class WindowsScanner
{
    private readonly Func<ManualVolumeSnapshot>? manualInventory;

    internal WindowsScanner(ScanProtectionContext context, TimeProvider clock, Func<IReadOnlyList<ManualVolume>> manualInventory)
        : this(context, clock, () => new ManualVolumeSnapshot(manualInventory(), [])) { }

    internal WindowsScanner(ScanProtectionContext context, TimeProvider clock, Func<ManualVolumeSnapshot> manualInventory)
        : this(context, clock) => this.manualInventory = manualInventory;

    /// <summary>Checks inventory, protections, access and root identities; does not enumerate candidate files.</summary>
    public Task<ManualScanPreparation> PrepareManualAsync(ManualScanRequest request, CancellationToken cancellationToken = default) =>
        PrepareManualAsync(request, null, cancellationToken);

    public Task<ManualScanPreparation> PrepareCatalogManualAsync(ManualScanRequest request, DetectionCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(catalog);
        try
        {
            var session = request.Settings ?? ScanSettings.Default;
            var settings = IntersectManualRestrictions(session, catalog);
            var restricted = new ManualScanRequest(request.Mode, request.Scope, request.Selections, settings, request.Limits);
            return PrepareManualAsync(restricted, catalog, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return Task.FromResult(new ManualScanPreparation(ScanStatus.Refused, [], null, SkipReason.SettingsUnavailable));
        }
    }

    private Task<ManualScanPreparation> PrepareManualAsync(ManualScanRequest request, DetectionCatalog? catalog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var wait = ScopeWait(null, cancellationToken);
        return ReadAsync(wait, cancellationToken, () => PrepareManual(request, catalog, wait), stop => stop switch
        {
            ReadStop.Cancelled => new(ScanStatus.Cancelled, [], null, SkipReason.Cancelled),
            ReadStop.Busy => new(ScanStatus.Refused, [], null, SkipReason.ScanBusy),
            _ => new(ScanStatus.Refused, [], null, SkipReason.ElapsedLimit)
        });
    }

    /// <summary>Inspects only the frozen effective roots, using the same read slot as the folder and MCP APIs.</summary>
    public Task<ScanResult> ScanManualAsync(ManualScanPlan plan, CancellationToken cancellationToken = default,
        IProgress<ManualScanProgress>? progress = null) =>
        ScanManualAsync(plan, cancellationToken, progress, savedSource: null);

    private Task<ScanResult> ScanManualAsync(ManualScanPlan plan, CancellationToken cancellationToken,
        IProgress<ManualScanProgress>? progress, SavedManualSource? savedSource)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return ScanOnlyAsync();

        async Task<ScanResult> ScanOnlyAsync() => (await ScanManualReportAsync(plan, cancellationToken, progress,
            savedSource, inspectProjectFolders: false).ConfigureAwait(false)).Scan;
    }

    internal Task<ManualProjectScanResult> ScanManualProjectFoldersAsync(ManualScanPlan plan,
        CancellationToken cancellationToken = default, IProgress<ManualScanProgress>? progress = null,
        ApprovedRootRegistry? registry = null, ApprovedRootSelection? selection = null, bool inspectNpm = false)
    {
        var saved = registry is not null && selection is not null &&
            plan is PreparedManualScan { Request.Selections.Length: 1 } prepared &&
            prepared.Request.Selections[0] == selection.Path && IsApprovedRootPlan(plan, selection)
            ? new SavedManualSource(registry, selection, cancellationToken) : null;
        return ScanManualReportAsync(plan, cancellationToken, progress, saved, inspectProjectFolders: true,
            inspectNpm: inspectNpm && registry is null && selection is null);
    }

    private async Task<ManualProjectScanResult> ScanManualReportAsync(ManualScanPlan plan, CancellationToken cancellationToken,
        IProgress<ManualScanProgress>? progress, SavedManualSource? savedSource, bool inspectProjectFolders,
        bool inspectNpm = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan is not PreparedManualScan prepared || !ReferenceEquals(prepared.Owner, this))
            return new(new(ScanStatus.Refused, [],
                ImmutableDictionary<SkipReason, int>.Empty.Add(SkipReason.InvalidRoot, 1), default, 0), []);

        var observation = BeginManualObservation(prepared, savedSource);
        var projects = inspectProjectFolders && prepared.Request is { Mode: CleanMode.AiDev, Scope: ManualScopeKind.Folders };
        var report = await ReadManualReportAsync(prepared, cancellationToken, progress, projects, projects && inspectNpm)
            .ConfigureAwait(false);
        PublishManualObservation(observation, report.Scan, cancellationToken);
        return report;
    }

    private async Task<ScanResult> ReadManualAsync(PreparedManualScan prepared, CancellationToken cancellationToken) =>
        (await ReadManualReportAsync(prepared, cancellationToken, null, inspectProjectFolders: false).ConfigureAwait(false)).Scan;

    private Task<ManualProjectScanResult> ReadManualReportAsync(PreparedManualScan prepared, CancellationToken cancellationToken,
        IProgress<ManualScanProgress>? progress, bool inspectProjectFolders, bool inspectNpm = false)
    {
        var request = new ScanRequest(prepared.Request.Mode, prepared.Roots.Select(root => root.Target.Path.Value),
            prepared.Request.Settings, prepared.Request.Limits);
        var wait = new ScanWait(request.Limits.MaxElapsed, cancellationToken, null);
        ManualProjectScanResult? primary = null;
        ManualProjectScanResult? beforeNpm = null;
        CatalogSnapshot? npmCatalog = null;
        bool capturedNpmPolicy = false;
        void Report(ManualScanProgress snapshot)
        {
            if (!wait.IsStopped())
                progress?.Report(snapshot);
        }
        return ReadAsync(wait, cancellationToken, () =>
            {
                var operation = new ScanOperation(request, context, clock, wait.IsStopped, wait,
                    manual: new(prepared.Policy, prepared.Roots, prepared.Preview, Report, prepared.Catalog,
                        inspectProjectFolders, inspectNpm));
                var result = new ManualProjectScanResult(operation.Run(), operation.ProjectFolders);
                if (operation.HasPendingBuildInspection && !wait.IsStopped())
                {
                    // Only an already-completed primary report can survive a supplemental wall timeout.
                    Volatile.Write(ref primary, result);
                    result = operation.CompleteBuildInspection(result);
                }
                if (!inspectNpm || result.Scan.Status is ScanStatus.Cancelled or ScanStatus.Refused)
                    return result;
                Volatile.Write(ref beforeNpm, result);
                return result with { Npm = operation.CompleteNpmInspection(result.Scan, CheckNpmPolicy) };
            }, StopReport);

        void CheckNpmPolicy(Action checkpoint)
        {
            var (policy, catalog) = ReloadPermanentPolicy(prepared, checkpoint);
            if (!prepared.Policy.SameAs(policy) || policy.IsDisabled(CleanMode.AiDev) ||
                capturedNpmPolicy && !SameCleanupRevision(npmCatalog, catalog) ||
                prepared.Catalog is { } preview && catalog is not null && !SameDetectionPolicy(preview, catalog.Catalog))
                throw new ScanPolicyException(SkipReason.SnapshotChanged);
            npmCatalog = catalog;
            capturedNpmPolicy = true;
        }

        ManualProjectScanResult StopReport(ReadStop stop)
        {
            if (stop == ReadStop.Elapsed && !cancellationToken.IsCancellationRequested)
            {
                var elapsed = ImmutableDictionary<SkipReason, int>.Empty.Add(SkipReason.ElapsedLimit, 1);
                if (Volatile.Read(ref beforeNpm) is { } finished)
                    return finished with { Npm = new([], elapsed) };
                if (Volatile.Read(ref primary) is { } baseReport)
                    return baseReport with { BuildOmissions = elapsed, Npm = inspectNpm ? new([], elapsed) : null };
            }
            if (stop == ReadStop.Elapsed && cancellationToken.IsCancellationRequested)
                stop = ReadStop.Cancelled;
            return new(stop switch
            {
                ReadStop.Cancelled => wait.Stop(ScanStatus.Cancelled, SkipReason.Cancelled),
                ReadStop.Busy => wait.Stop(ScanStatus.Refused, SkipReason.ScanBusy),
                _ => wait.Stop(ScanStatus.Partial, SkipReason.ElapsedLimit)
            }, []);
        }
    }

    public async Task<ScanRevalidation> RevalidateManualAsync(ManualScanPlan plan, CleanItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (plan is not PreparedManualScan { Request.Scope: ManualScopeKind.Folders } prepared ||
            !ReferenceEquals(prepared.Owner, this))
            return new(false, SkipReason.InvalidRoot);
        if (item.IsDirectory || item.Kind != CandidateKind.StaleUserTemporaryFile || item.InspectionReason is not null)
            return new(false, item.InspectionReason ?? SkipReason.OutsideRuleScope);
        var result = await ReadManualAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (result.Status == ScanStatus.Cancelled)
            return new(false, SkipReason.Cancelled);
        if (result.Status != ScanStatus.Complete)
            return new(false, RevalidationOmission(result));
        return result.Items.Any(current => current.Kind == item.Kind && current.Rule.Id == item.Rule.Id
            && current.FullPath.Equals(item.FullPath, StringComparison.Ordinal)
            && current.Identity == item.Identity && current.Snapshot == item.Snapshot)
            ? new(true, null) : new(false, SkipReason.SnapshotChanged);
    }

    private ManualScanPreparation PrepareManual(ManualScanRequest request, DetectionCatalog? catalog, ScanWait wait)
    {
        void Check() => Checkpoint(wait);
        var environment = new ScanEnvironment(context, Check, scoped: true);
        try
        {
            Check();
            var policy = environment.LoadPolicy(request.Settings, catalog is null ? request.Mode : null);
            var wholeComputer = request.Scope == ManualScopeKind.WholeComputer;
            var inventory = request.Scope switch
            {
                ManualScopeKind.WholeComputer => manualInventory?.Invoke() ?? Native.SnapshotManualVolumes(Check),
                ManualScopeKind.Volumes => manualInventory?.Invoke(),
                _ => null
            };
            var entries = ManualSelections(request, inventory?.Drives);
            var mounts = wholeComputer ? inventory!.Mounts : [];
            if (entries.Length > ManualVolumeSnapshot.Limit || mounts.Count > ManualVolumeSnapshot.Limit)
                return new(ScanStatus.Refused, [], null, SkipReason.TraversalCapacity);

            HashSet<string> ambiguous = wholeComputer
                ? entries.GroupBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Select(entry => entry.Root).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                    .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
            var preview = new ManualRootSelection[entries.Length];
            var candidates = new List<(int Index, ManualSearchRoot Root)>();
            ImmutableArray<ManualPathComponent> explicitFileAncestors = [];
            for (var index = 0; index < entries.Length; index++)
            {
                Check();
                var (label, input) = entries[index];
                try
                {
                    var isVolume = request.Scope != ManualScopeKind.Folders;
                    if (ambiguous.Contains(label))
                        throw new ScanIoException(SkipReason.AmbiguousPath);
                    if (input is null)
                        throw new ScanIoException(isVolume ? SkipReason.UnsupportedVolume : SkipReason.InvalidRoot);
                    if (!ScanPath.TryParse(input, allowVolume: isVolume, out var path))
                        throw new ScanIoException(SkipReason.InvalidRoot);
                    var sourceMode = isVolume ? CleanMode.AiDev : request.Mode;
                    using var source = ManualRootAnchor.Open(environment, policy.Protection, path, sourceMode, Check);
                    var sourceAnchor = ManualRootAnchor.Capture(source.Leaf, Check);
                    var targetAnchor = sourceAnchor;
                    if (isVolume && request.Mode == CleanMode.General)
                    {
                        var physical = PhysicalPath.Of(source.Leaf);
                        var temp = policy.Protection.TempRoot;
                        if (!temp.Contains(physical))
                        {
                            if (!physical.Contains(temp))
                                throw new ScanIoException(SkipReason.OutsideRuleScope);
                            var tempPath = path.Drive + string.Join('\\', temp.Parts);
                            if (!ScanPath.TryParse(tempPath, false, out var parsed))
                                throw new ScanIoException(SkipReason.InvalidRoot);
                            using var target = ManualRootAnchor.Open(environment, policy.Protection, parsed, request.Mode,
                                Check, sourceAnchor.VolumeRoot);
                            if (!PhysicalPath.Comparer.Equals(temp, PhysicalPath.Of(target.Leaf)))
                                throw new ScanIoException(SkipReason.ObjectChanged);
                            targetAnchor = ManualRootAnchor.Capture(target.Leaf, Check);
                        }
                        else if (policy.Protection.CheckRoot(physical, request.Mode) is { } rejection)
                            throw new ScanIoException(rejection);
                    }
                    candidates.Add((index, new(label, sourceAnchor, sourceMode, targetAnchor)));
                    if (request is { Scope: ManualScopeKind.Folders, Mode: CleanMode.AiDev, Selections.Length: 1 })
                        explicitFileAncestors = [.. source.Nodes.Select(ManualFileComponent)];
                }
                catch (ScanIoException ex)
                {
                    preview[index] = new(label, null, ex.Reason);
                }
            }

            var accepted = ImmutableArray.CreateBuilder<ManualSearchRoot>();
            foreach (var (index, root) in candidates.OrderBy(candidate => candidate.Root.Target.Physical.Parts.Length))
            {
                Check();
                if (accepted.Any(parent => parent.Target.Physical.Contains(root.Target.Physical)))
                    preview[index] = new(root.Label, null, SkipReason.DuplicateRoot);
                else
                {
                    accepted.Add(root);
                    preview[index] = new(root.Label, root.Target.Path.Value, null);
                }
            }
            ImmutableArray<ManualRootSelection> selections = [.. preview];
            if (mounts.Count > 0)
                selections = AppendUnrepresentedMounts(selections, mounts,
                    accepted.Where(root => IsDosRoot(root.Label)).Select(root => root.Source.Identity.VolumeId).ToHashSet(), Check);
            Check();
            if (accepted.Count == 0)
                return new(ScanStatus.Refused, selections, null, selections.IsEmpty ? SkipReason.InvalidRoot : null);
            var partial = selections.Any(root => IsIncompleteSelection(root.Omission));
            var cleanupPolicy = !partial && request is { Scope: ManualScopeKind.Folders, Mode: CleanMode.General } &&
                (context is null || isolatedPermanentFixture) ? ObserveCleanupPolicy(environment, Check) : null;
            var plan = new PreparedManualScan(this, request, policy, accepted.ToImmutable(), selections, catalog,
                cleanupPolicy, explicitFileAncestors);
            return new(partial ? ScanStatus.Partial : ScanStatus.Complete, selections, plan);
        }
        catch (ScanPolicyException ex)
        {
            return new(ScanStatus.Refused, [], null, ex.Reason);
        }
        catch (Exception ex) when (ex is ScanIoException or IOException or UnauthorizedAccessException or SecurityException)
        {
            var reason = ex is ScanIoException io ? io.Reason : ex is UnauthorizedAccessException or SecurityException
                ? SkipReason.AccessDenied : SkipReason.ObjectUnavailable;
            return new(ScanStatus.Refused, [], null, reason);
        }
    }

    internal static bool IsIncompleteSelection(SkipReason? omission) =>
        omission is not (null or SkipReason.DuplicateRoot);

    private static ImmutableArray<ManualRootSelection> AppendUnrepresentedMounts(ImmutableArray<ManualRootSelection> preview,
        IReadOnlyList<ManualMountedVolume> mounts, HashSet<Guid> represented, Action checkpoint)
    {
        var combined = preview.ToBuilder();
        void Omit(string label)
        {
            checkpoint();
            if (combined.Count >= ManualVolumeSnapshot.Limit)
                throw new ScanIoException(SkipReason.TraversalCapacity);
            combined.Add(new(label, null, SkipReason.UnsupportedVolume));
        }

        foreach (var mount in mounts)
        {
            checkpoint();
            // Only roots that survived normal scope, access, and identity validation can
            // represent a mount. A letter mentioned by Mount Manager does not prove that.
            if (mount.VolumeId is { } id && represented.Contains(id))
                continue;
            var name = DisplaySelection(mount.VolumeName);
            if (mount.Paths.Count == 0)
                Omit(name);
            else
                foreach (var path in mount.Paths)
                {
                    var label = DisplaySelection(path);
                    Omit(label == "—" ? name : IsDosRoot(path) ? $"{label} ({name})" : label);
                }
        }
        return combined.ToImmutable();
    }

    private static bool IsDosRoot(string path) => ScanPath.TryParse(path, true, out var parsed) && parsed.Parts.Length == 0;

    private static ManualVolume[] ManualSelections(ManualScanRequest request, IReadOnlyList<ManualVolume>? drives)
    {
        if (request.Scope == ManualScopeKind.Folders)
            return [.. request.Selections.Select(path => new ManualVolume(DisplaySelection(path), path))];
        if (request.Scope == ManualScopeKind.WholeComputer)
            return [.. drives!.Take(ManualVolumeSnapshot.Limit + 1)
                .OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)];

        return [.. request.Selections.Select(input =>
        {
            if (!ScanPath.TryParse(input, true, out var path) || path.Parts.Length != 0)
                return new ManualVolume(DisplaySelection(input), "");
            if (drives is null)
                return new ManualVolume(path.Drive, path.Drive);
            var match = drives.FirstOrDefault(entry => entry.Label.Equals(path.Drive, StringComparison.OrdinalIgnoreCase));
            return new ManualVolume(path.Drive, match.Root);
        })];
    }

    private static string DisplaySelection(string? input) => input is { Length: > 0 and <= ScanPath.MaxLength }
        ? input : "—";

    private sealed class PreparedManualScan(WindowsScanner owner, ManualScanRequest request, EffectiveScanPolicy policy,
        ImmutableArray<ManualSearchRoot> roots, ImmutableArray<ManualRootSelection> preview, DetectionCatalog? catalog,
        CleanupPolicyEvidence? cleanupPolicy, ImmutableArray<ManualPathComponent> explicitFileAncestors) : ManualScanPlan
    {
        internal WindowsScanner Owner { get; } = owner;
        internal ManualScanRequest Request { get; } = request;
        internal EffectiveScanPolicy Policy { get; } = policy;
        internal ImmutableArray<ManualSearchRoot> Roots { get; } = roots;
        internal ImmutableArray<ManualRootSelection> Preview { get; } = preview;
        internal DetectionCatalog? Catalog { get; } = catalog;
        internal CleanupPolicyEvidence? CleanupPolicy { get; } = cleanupPolicy;
        internal ImmutableArray<ManualPathComponent> ExplicitFileAncestors { get; } = explicitFileAncestors;
    }
}

internal sealed record ManualTraversal(EffectiveScanPolicy Policy, ImmutableArray<ManualSearchRoot> Roots,
    ImmutableArray<ManualRootSelection> Preview, Action<ManualScanProgress> Report, DetectionCatalog? Catalog,
    bool InspectProjectFolders, bool InspectNpm = false);
internal sealed record ManualSearchRoot(string Label, ManualRootAnchor Source, CleanMode SourceMode, ManualRootAnchor Target);

internal sealed record ManualRootAnchor(ScanPath Path, PhysicalPath Physical, FileIdentity Identity, long Created,
    FileIdentity VolumeRoot)
{
    internal static NodeChain Open(ScanEnvironment environment, ProtectionPolicy protection, ScanPath path,
        CleanMode mode, Action checkpoint, FileIdentity? expectedVolumeRoot = null)
    {
        checkpoint();
        Native.RequireManualDrive(path.Drive, expectedVolumeRoot?.VolumeId);
        return environment.OpenRoot(path, protection, [mode], expectedVolumeRoot);
    }

    internal static ManualRootAnchor Capture(WindowsNode node, Action checkpoint)
    {
        if (!ScanPath.TryParse(node.FullPath, true, out var canonical))
            throw new ScanIoException(SkipReason.AmbiguousPath);
        node.GuardChain();
        var identity = node.ReadLiveAnchor(checkpoint);
        checkpoint();
        Native.RequireManualDrive(canonical.Drive, identity.VolumeId);
        var volumeRoot = node;
        while (volumeRoot.Parent is { } parent)
            volumeRoot = parent;
        return new(canonical, PhysicalPath.Of(node), identity, node.Initial.Created, volumeRoot.Identity);
    }

    internal void Match(WindowsNode node, Action checkpoint)
    {
        var current = Capture(node, checkpoint);
        if (VolumeRoot != current.VolumeRoot || Identity != current.Identity || Created != current.Created ||
            !Path.Value.Equals(current.Path.Value, StringComparison.Ordinal))
            throw new ScanIoException(SkipReason.ObjectChanged);
    }
}

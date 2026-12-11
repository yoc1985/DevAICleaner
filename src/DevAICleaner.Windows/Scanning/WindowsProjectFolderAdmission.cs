using System.Security;
using DevAICleaner.Core;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

internal sealed record ProjectFolderSnapshot(DotnetCleanupFolderEvidence Tree, ProjectFolderGitEvidence Git,
    CatalogSnapshot? Catalog)
{
    internal bool Matches(ProjectFolderSnapshot? other) => other is not null && Tree.Matches(other.Tree) && Git == other.Git
        && (Catalog is null ? other.Catalog is null : Catalog.IsSameRevision(other.Catalog));
}

public sealed partial class WindowsScanner
{
    private long folderObservationRevision;
    private (PreparedManualScan Plan, ProjectFolderSnapshot Snapshot)? latestFolderObservation;

    internal async Task<ProjectFolderSnapshot?> ObserveProjectFolderAsync(ManualScanPlan plan,
        DotnetCleanupFolderEvidence finding, CancellationToken token)
    {
        if (ExactProjectFolderPlan(plan, finding) is not { } prepared)
            return null;

        long revision;
        lock (ownerLock)
        {
            revision = ++folderObservationRevision;
            latestFolderObservation = null;
        }
        var wait = new ScanWait(prepared.Request.Limits.MaxElapsed, token, null);
        var snapshot = await ReadAsync(wait, token, () => ReadProjectFolderSnapshot(prepared, finding, wait), _ => null)
            .ConfigureAwait(false);
        lock (ownerLock)
        {
            if (snapshot is null || revision != folderObservationRevision || token.IsCancellationRequested)
                return null;
            latestFolderObservation = (prepared, snapshot);
            return snapshot;
        }
    }

    private PreparedManualScan? ExactProjectFolderPlan(ManualScanPlan plan, DotnetCleanupFolderEvidence finding)
    {
        if (plan is not PreparedManualScan
            {
                Request: { Mode: CleanMode.AiDev, Scope: ManualScopeKind.Folders, Selections.Length: 1 },
                Roots: [var selected], Preview: [{ Omission: null }]
            } prepared || !ReferenceEquals(prepared.Owner, this))
            return null;

        var anchor = selected.Target;
        var relative = ProjectFolderName(finding.Kind);
        return relative is not null && finding.ProjectPath == anchor.Path.Value && finding.SearchRoot == anchor.Path.Value
            && finding.ProjectIdentity == anchor.Identity && finding.Entries is [{ RelativePath: "", Directory: true }, ..]
            && finding.FullPath == Path.Combine(anchor.Path.Value, relative.Replace('/', '\\')) ? prepared : null;
    }

    // Both actions use this nonmutating proof; neither inherits the other's review or consent.
    private ProjectFolderSnapshot? ReadProjectFolderSnapshot(PreparedManualScan prepared,
        DotnetCleanupFolderEvidence finding, ScanWait wait, bool requireRecycleRule = false,
        Action<WindowsNode, ProjectFolderGitEvidence, CatalogSnapshot?, ScanOperation>? beforeManifestRead = null)
    {
        var anchor = prepared.Roots[0].Target;
        var relative = ProjectFolderName(finding.Kind)!; // Already checked by ExactProjectFolderPlan.
        var target = finding.Entries[0];
        void Check() => Checkpoint(wait);
        try
        {
            var (policy, catalog) = ReloadPermanentPolicy(prepared, Check);
            if (!PolicyMatches(policy, catalog))
                return null;

            var environment = new ScanEnvironment(context, Check, scoped: true);
            using var root = ManualRootAnchor.Open(environment, policy.Protection, anchor.Path, CleanMode.AiDev,
                Check, anchor.VolumeRoot);
            anchor.Match(root.Leaf, Check);
            var git = ProjectFolderGitEvidence.Probe(root.Leaf, relative, Check);
            if (git is null || git.Project != anchor.Identity || git.Candidate != target.Identity)
                return null;

            var operation = RunDotnetFolderScan(prepared, wait);
            // Probe before the manifest opens share-read handles on these objects, or
            // our own handles would deny DELETE access.
            beforeManifestRead?.Invoke(root.Leaf, git, catalog, operation);
            // Recheck Git and policy while the exact tree and payload handles are still open.
            var tree = operation.ReadSelectedDotnetFolder(finding, (project, candidate) =>
            {
                if (candidate.Identity != git.Candidate || ProjectFolderGitEvidence.Probe(project, relative, Check) != git)
                    throw new ScanIoException(SkipReason.GitUnverified);
                var (finalPolicy, finalCatalog) = ReloadPermanentPolicy(prepared, Check);
                if (!PolicyMatches(finalPolicy, finalCatalog) || !SameCleanupRevision(catalog, finalCatalog))
                    throw new ScanPolicyException(SkipReason.SnapshotChanged);
            });
            if (tree is null)
                return null;

            anchor.Match(root.Leaf, Check);
            Check();
            return new(tree, git, catalog);
        }
        catch (Exception ex) when (ex is ScanIoException or ScanPolicyException or IOException
            or UnauthorizedAccessException or SecurityException or OperationCanceledException)
        {
            return null;
        }

        bool PolicyMatches(EffectiveScanPolicy policy, CatalogSnapshot? catalog) =>
            ProjectFolderPolicyMatches(prepared, policy, catalog) &&
            (!requireRecycleRule || catalog is null || catalog.Catalog.ForMode(CleanMode.AiDev).Any(rule =>
                ReferenceEquals(rule.FactoryRuleForVerification, policy.Catalog.Development)));
    }

    private static string? ProjectFolderName(DotnetCleanupFolderKind kind) => kind switch
    {
        DotnetCleanupFolderKind.Bin => "bin",
        DotnetCleanupFolderKind.RestoreObj => "obj",
        _ => null
    };

    private static bool ProjectFolderPolicyMatches(PreparedManualScan prepared, EffectiveScanPolicy current,
        CatalogSnapshot? catalog) => !current.IsDisabled(CleanMode.AiDev) && prepared.Policy.SameAs(current)
        && (prepared.Catalog is null || catalog is not null && SameDetectionPolicy(prepared.Catalog, catalog.Catalog));
}

using System.Security;
using DevAICleaner.Core;
using DevAICleaner.Windows.ManualSelection;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

internal readonly record struct CpythonPairMember(string FullPath, FileIdentity Identity, FileStamp Stamp);

// Point-in-time metadata only; neither producer provenance nor Git nonmembership or action authority.
internal sealed record CpythonCacheLeafObservation(CpythonPairMember Project, CpythonPairMember CacheDirectory,
    CpythonPairMember Cache, CpythonPairMember Source, CleanItem Hit, CatalogRevision? PolicyRevision);

public sealed partial class WindowsScanner
{
    private const string CpythonCacheDirectory = "__pycache__", CpythonCacheSuffix = ".cpython-314.pyc";

    internal Task<CpythonCacheLeafObservation?> ObserveCpythonCacheLeafAsync(ScanResult scan, CleanItem hit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(hit);
        return ReadCpythonCacheLeafAsync(scan, hit, null, cancellationToken);
    }

    internal Task<CpythonCacheLeafObservation?> RecheckCpythonCacheLeafAsync(CpythonCacheLeafObservation previous,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        return ReadCpythonCacheLeafAsync(null, previous.Hit, previous, cancellationToken);
    }

    private async Task<CpythonCacheLeafObservation?> ReadCpythonCacheLeafAsync(ScanResult? expectedScan,
        CleanItem hit, CpythonCacheLeafObservation? previous, CancellationToken token)
    {
        const CleanMode mode = CleanMode.AiDev;
        if (hit is not { IsDirectory: false, Kind: CandidateKind.InspectionOnly,
                InspectionReason: SkipReason.CustomRuleInspection })
            return null;

        ManualObservation owned;
        lock (ownerLock)
        {
            if (token.IsCancellationRequested ||
                manualObservation is not { Result: { Status: ScanStatus.Complete } scan, SavedSource: null } current ||
                expectedScan is not null && !ReferenceEquals(expectedScan, scan) ||
                !scan.Items.Any(item => ReferenceEquals(item, hit)))
                return null;
            owned = current;
        }

        if (owned.Plan is not
            {
                Request: { Mode: mode, Scope: ManualScopeKind.Folders, Selections: [var selection] },
                Roots: [var selected], Preview: [{ Omission: null }], CpythonPolicy: { } scanPolicy
            } plan)
            return null;

        var anchor = selected.Target;
        if (!ScanPath.TryParse(selection, allowVolume: false, out var picked) || picked.Value != anchor.Path.Value ||
            !TryGetCpythonPairNames(anchor.Path, hit.FullPath, out var cacheName, out var sourceName))
            return null;

        var wait = new ScanWait(plan.Request.Limits.MaxElapsed, token, null);
        var result = await ReadAsync(wait, token, Observe, _ => null).ConfigureAwait(false);
        lock (ownerLock)
            return token.IsCancellationRequested || wait.DeadlineReached || !ReferenceEquals(manualObservation, owned)
                ? null : result;

        CpythonCacheLeafObservation? Observe()
        {
            void Check()
            {
                Checkpoint(wait);
                lock (ownerLock)
                    if (!ReferenceEquals(manualObservation, owned))
                        throw new ScanIoException(SkipReason.IncompleteScan);
            }

            try
            {
                var (policy, catalog) = ReloadPermanentPolicy(plan, Check);
                if (!plan.Policy.SameAs(policy) || policy.IsDisabled(mode) ||
                    !SameCleanupRevision(scanPolicy.Snapshot, catalog) ||
                    catalog is not null && !SameDetectionPolicy(scanPolicy.Catalog, catalog.Catalog) ||
                    previous is not null && previous.PolicyRevision != catalog?.Revision)
                    return null;

                var environment = new ScanEnvironment(context, Check, scoped: true);
                using var chain = ManualRootAnchor.Open(environment, policy.Protection, anchor.Path, mode, Check, anchor.VolumeRoot);
                var project = chain.Leaf;
                anchor.Match(project, Check);
                Check();
                using var directory = project.Open(CpythonCacheDirectory, exactName: true);
                RequireMember(directory, policy.Protection, directory: true, Check);
                CheckGit(final: false);

                Check();
                using var cache = directory.Open(cacheName, hit.Identity.FileId, exactName: true);
                RequireMember(cache, policy.Protection, directory: false, Check);
                if (cache.Identity != hit.Identity || cache.FullPath != hit.FullPath ||
                    ScanOperation.DevelopmentSnapshotOf(cache, policy.Catalog, policy.Catalog.Development, hit.Rule.Id) != hit.Snapshot)
                    return null;

                Check();
                using var source = project.Open(sourceName, exactName: true);
                RequireMember(source, policy.Protection, directory: false, Check);
                var pair = new CpythonCacheLeafObservation(Member(project), Member(directory), Member(cache), Member(source),
                    hit, scanPolicy.Snapshot?.Revision);
                if (previous is not null && pair != previous)
                    return null;

                var (finalPolicy, finalCatalog) = ReloadPermanentPolicy(plan, Check);
                if (!policy.SameAs(finalPolicy) || !SameCleanupRevision(catalog, finalCatalog))
                    return null;

                CheckGit(final: true);
                anchor.Match(project, Check);
                Check();
                project.RequireNoDirectoryDataStreams();
                VerifyStamp(project);
                RequireMember(directory, finalPolicy.Protection, directory: true, Check);
                RequireMember(cache, finalPolicy.Protection, directory: false, Check);
                RequireMember(source, finalPolicy.Protection, directory: false, Check);
                Check();
                return pair;

                void CheckGit(bool final)
                {
                    if (chain.Nodes.Count != plan.ExplicitFileAncestors.Length)
                        throw new ScanIoException(SkipReason.ObjectChanged);

                    // Same volume-to-project boundary as a DG4a direct file. Include the
                    // extra cache directory, which is not part of the prepared root chain.
                    if (!final)
                        CheckCacheDirectoryGit();
                    for (var offset = 0; offset < chain.Nodes.Count; offset++)
                    {
                        Check();
                        var index = final ? offset : chain.Nodes.Count - 1 - offset;
                        if (ManualFileComponent(chain.Nodes[index]) != plan.ExplicitFileAncestors[index])
                            throw new ScanIoException(SkipReason.ObjectChanged);
                        CheckLocalGit(chain, index, final, plan, Check);
                    }
                    if (final)
                        CheckCacheDirectoryGit();
                }

                void CheckCacheDirectoryGit()
                {
                    Check();
                    VerifyStamp(directory);
                    ManualFileGit.RequireNoLocalEvidence(directory, Check);
                    Check();
                    VerifyStamp(directory);
                }
            }
            catch (Exception ex) when (ex is ScanIoException or ScanPolicyException or IOException
                or UnauthorizedAccessException or SecurityException or OperationCanceledException)
            {
                return null;
            }
        }
    }

    private static void RequireMember(WindowsNode node, ProtectionPolicy protection, bool directory, Action check)
    {
        check();
        if (node.Directory != directory || !directory && node.Initial.Links != 1)
            throw new ScanIoException(SkipReason.UnsafeFile);
        if (protection.CheckEntry(node.Parent!, new(node.Name, node.Identity.FileId, node.Initial.Attributes),
                CleanMode.AiDev) is { } reason)
            throw new ScanIoException(reason);

        if (directory)
            node.RequireNoDirectoryDataStreams();
        else
            node.RequireUnnamedStream();
        VerifyStamp(node);
    }

    private static void VerifyStamp(WindowsNode node)
    {
        node.GuardChain();
        node.RequireLiveFileIdentity();
        if (node.ReadStamp() != node.Initial)
            throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private static CpythonPairMember Member(WindowsNode node) => new(node.FullPath, node.Identity, node.Initial);

    private static bool TryGetCpythonPairNames(ScanPath project, string path, out string cache, out string source)
    {
        cache = source = "";
        if (!ScanPath.TryParse(path, allowVolume: false, out var file) || file.Parts.Length != project.Parts.Length + 2 ||
            !file.Parts.Take(project.Parts.Length).SequenceEqual(project.Parts, StringComparer.Ordinal) ||
            file.Drive != project.Drive || file.Parts[^2] != CpythonCacheDirectory ||
            !file.Parts[^1].EndsWith(CpythonCacheSuffix, StringComparison.Ordinal))
            return false;

        cache = file.Parts[^1];
        var stem = cache[..^CpythonCacheSuffix.Length];
        if (stem.Length == 0 || !(char.IsAsciiLetter(stem[0]) || stem[0] == '_') ||
            !stem.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            return false;
        source = stem + ".py";
        return ScanPath.ValidName(source);
    }
}

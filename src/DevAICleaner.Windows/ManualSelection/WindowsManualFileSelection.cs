using System.Security;
using DevAICleaner.Core;
using DevAICleaner.Core.ManualSelection;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.ManualSelection;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

public sealed partial class WindowsScanner
{
    private sealed record SavedManualSource(ApprovedRootRegistry Registry, ApprovedRootSelection Selection,
        CancellationToken Generation);

    internal Action? BeforeManualFileFinalChecks { get; init; }

    /// <summary>
    /// Runs the ordinary manual scan, associating the reviewed single saved source with this generation.
    /// Completion is not proof of the saved entry's current validity or of any picked file.
    /// </summary>
    public Task<ScanResult> ScanApprovedRootManualAsync(ManualScanPlan plan, ApprovedRootRegistry registry,
        ApprovedRootSelection selection, CancellationToken generation = default,
        IProgress<ManualScanProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(selection);
        var saved = plan is PreparedManualScan { Request.Selections.Length: 1 } prepared &&
            prepared.Request.Selections[0] == selection.Path && IsApprovedRootPlan(plan, selection)
            ? new SavedManualSource(registry, selection, generation) : null;
        return ScanManualAsync(plan, generation, progress, saved);
    }

    /// <summary>
    /// Observes one exact direct child. Pass current session restrictions and cancel on lost local ownership.
    /// The caller must also reject results that arrive after its own generation or selection changed.
    /// </summary>
    public async Task<ManualFileCheck> CheckManualFileAsync(ScanResult observation, string fullPath, ScanSettings session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(session);
        if (cancellationToken.IsCancellationRequested)
            return new(null, SkipReason.Cancelled);

        ManualObservation owned;
        SavedManualSource saved;
        lock (ownerLock)
        {
            if (manualObservation is not { SavedSource: { } source } current ||
                !ReferenceEquals(current.Result, observation))
                return new(null, SkipReason.IncompleteScan);
            owned = current;
            saved = source;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, saved.Generation);
        var token = linked.Token;
        var wait = ScopeWait(null, token);
        var result = await ReadAsync(wait, token,
            () => ReadManualFile(owned, observation, saved, fullPath, session, wait, token),
            stop => new ManualFileCheck(null, stop switch
            {
                ReadStop.Cancelled => SkipReason.Cancelled,
                ReadStop.Busy => SkipReason.ScanBusy,
                _ => SkipReason.ElapsedLimit
            })).ConfigureAwait(false);

        lock (ownerLock)
        {
            // ReadAsync already suppresses late worker results. Also close the gap between
            // the last worker checkpoint and observation retirement on this scanner.
            if (token.IsCancellationRequested)
                return new(null, SkipReason.Cancelled);
            if (result.Evidence is not null && !ReferenceEquals(manualObservation, owned))
                return new(null, SkipReason.IncompleteScan);
            if (result.Evidence is not null && wait.DeadlineReached)
                return new(null, SkipReason.ElapsedLimit);
            return result;
        }
    }

    private ManualFileCheck ReadManualFile(ManualObservation owned, ScanResult observation, SavedManualSource saved,
        string fullPath, ScanSettings session, ScanWait wait, CancellationToken token)
    {
        return ReadManualFileCore(owned, observation, saved, fullPath, session, wait, token, GitCheck);

        void GitCheck(NodeChain chain, WindowsNode leaf, Action check, bool final)
        {
            if (final)
                for (var index = 0; index < chain.Nodes.Count; index++)
                    CheckLocalGit(chain, index, true, owned.Plan, check);
            else
                for (var index = chain.Nodes.Count - 1; index >= 0; index--)
                    CheckLocalGit(chain, index, false, owned.Plan, check);
        }
    }

    private ManualFileCheck ReadManualFileCore(ManualObservation owned, ScanResult observation, SavedManualSource saved,
        string fullPath, ScanSettings session, ScanWait wait, CancellationToken token,
        Action<NodeChain, WindowsNode, Action, bool> gitCheck)
    {
        const CleanMode mode = CleanMode.AiDev;
        var plan = owned.Plan;
        var anchor = plan.Roots[0].Target;
        try
        {
            Check();
            if (!ScanPath.TryParse(fullPath, allowVolume: false, out var file) || file.Value != fullPath ||
                file.Parts.Length != anchor.Path.Parts.Length + 1 ||
                fullPath != WindowsNode.Join(anchor.Path.Value, file.Parts[^1]))
                return new(null, SkipReason.AmbiguousPath);
            if (file.Parts.Any(part => part.Equals(plan.Policy.Catalog.IntermediateDirectory, StringComparison.OrdinalIgnoreCase)))
                return new(null, SkipReason.OutsideRuleScope);

            var (initial, catalog, settings) = ReadPolicy();
            VerifySaved();
            var environment = new ScanEnvironment(context, Check, scoped: true);
            using var chain = ManualRootAnchor.Open(environment, initial.Protection, anchor.Path, mode, Check, anchor.VolumeRoot);
            anchor.Match(chain.Leaf, Check);
            if (!plan.ExplicitFileAncestors.SequenceEqual(chain.Nodes.Select(ManualFileComponent)))
                throw new ScanIoException(SkipReason.ObjectChanged);

            var target = new PhysicalPath(anchor.Identity.VolumeId, file.Parts);
            if (settings.Contains(target) || initial.Protection.TempRoot.Contains(target))
                throw new ScanIoException(SkipReason.ProtectedPath);
            if (initial.Protection.CheckRoot(target, mode) is { } protectedTarget)
                throw new ScanIoException(protectedTarget);

            Check();
            // Open read data/attributes only, without following reparses. Reject a case
            // variant explicitly; the requested component is never silently normalized.
            using var leaf = chain.Leaf.Open(file.Parts[^1]);
            if (leaf.FullPath != fullPath)
                throw new ScanIoException(SkipReason.AmbiguousPath);
            if (leaf.Directory || leaf.Initial.Links != 1)
                throw new ScanIoException(SkipReason.UnsafeFile);
            if (initial.Protection.CheckEntry(chain.Leaf, new(leaf.Name, leaf.Identity.FileId, leaf.Initial.Attributes), mode)
                is { } rejected)
                throw new ScanIoException(rejected);
            leaf.RequireUnnamedStream();

            gitCheck(chain, leaf, Check, false);

            BeforeManualFileFinalChecks?.Invoke();
            var (current, latest, currentSettings) = ReadPolicy(catalog);
            if (!catalog.IsSameRevision(latest) || !initial.SameAs(current) ||
                !PhysicalPath.Comparer.Equals(settings, currentSettings))
                throw new ScanPolicyException(SkipReason.ProtectionUnavailable);
            VerifySaved();

            // Repeat the specific Git observation on the same held chain after policy rechecks.
            gitCheck(chain, leaf, Check, true);
            Check();
            leaf.GuardChain();
            leaf.RequireLiveFileIdentity();
            leaf.RequireUnnamedStream();
            var stamp = leaf.ReadStamp();
            if (stamp != leaf.Initial)
                throw new ScanIoException(SkipReason.SnapshotChanged);
            Native.RequireManualDrive(file.Drive, anchor.Identity.VolumeId);
            Check();
            return new(new ManualFileEvidence(observation, saved.Selection, fullPath, plan.ExplicitFileAncestors,
                new(leaf.Identity, stamp.Created, stamp.Written, stamp.Changed, stamp.Size, stamp.Attributes, stamp.Links)), null);
        }
        catch (ScanIoException ex) { return new(null, ex.Reason); }
        catch (ScanPolicyException ex) { return new(null, ex.Reason); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new(null, SkipReason.ObjectUnavailable);
        }

        void Check()
        {
            Checkpoint(wait);
            lock (ownerLock)
                if (!ReferenceEquals(manualObservation, owned))
                    throw new ScanIoException(SkipReason.IncompleteScan);
        }

        void VerifySaved()
        {
            Check();
            if (!saved.Registry.Verify(saved.Selection, session, token))
                throw new ScanIoException(SkipReason.InvalidRoot);
            Check();
        }

        (EffectiveScanPolicy Policy, CatalogSnapshot Catalog, PhysicalPath Settings) ReadPolicy(CatalogSnapshot? previous = null)
        {
            Check();
            var host = new ScanEnvironment(context, Check, scoped: true).ResolveHost();
            // Read the same preferences as the scanner and saved-root workflow. A caller
            // cannot compose evidence using an unrelated registry/isolated preferences folder.
            if (host.SettingsFile is not { } settingsFile ||
                Path.GetDirectoryName(settingsFile.Value) != saved.Selection.Source.Location)
                throw new ScanPolicyException(SkipReason.SettingsUnavailable);
            var settingsPath = new PhysicalPath(Native.ResolveVolume(settingsFile.Drive), settingsFile.Parts[..^1]);
            var store = new DetectionCatalogStore(saved.Selection.Source.Location);
            var snapshot = store.Open(previous).Snapshot ?? throw new ScanPolicyException(SkipReason.SettingsUnavailable);
            var current = new ScanEnvironment(host, Check, scoped: true)
                .LoadPolicy(IntersectManualRestrictions(session, snapshot.Catalog));
            // Compare effective restrictions from the reviewed scan, not factory action
            // eligibility or editable detection matches.
            if (!plan.Policy.SameAs(current))
                throw new ScanPolicyException(SkipReason.ProtectionUnavailable);
            Check();
            return (current, snapshot, settingsPath);
        }
    }

    private static void CheckLocalGit(NodeChain chain, int index, bool final, PreparedManualScan plan, Action check)
    {
        check();
        var directory = chain.Nodes[index];
        if (final)
            directory.RequireLiveFileIdentity();
        var before = directory.ReadStamp();
        if (before.Created != plan.ExplicitFileAncestors[index].CreationFileTime)
            throw new ScanIoException(SkipReason.ObjectChanged);
        try { ManualFileGit.RequireNoLocalEvidence(directory, check); }
        catch (ScanIoException ex) when (final && ex.Reason == SkipReason.GitMetadata)
        {
            throw new ScanIoException(SkipReason.GitUnverified);
        }
        check();
        if (directory.ReadStamp() != before)
            throw new ScanIoException(SkipReason.GitUnverified);
    }

    private static ManualPathComponent ManualFileComponent(WindowsNode node) =>
        new(node.Name, node.Identity, node.Initial.Created);
}

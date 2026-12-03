using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using Microsoft.Win32.SafeHandles;

namespace DevAICleaner.Windows.Scanning;

public enum ManualPermanentStatus { NotProcessed, Deleted, Rejected, Failed, Indeterminate }

public enum ManualPermanentReason
{
    None, InvalidObservation, Ineligible, Cancelled, Busy, Missing, Contended, AccessDenied, Protected, Changed,
    PolicyChanged, PolicyUnavailable, UnsupportedVolume, Unavailable, NativeFailure, CompletionUnverified, CommitRefused
}

/// <summary>One row's outcome. If <paramref name="StopsBatch"/> is true, the caller must not admit another row.</summary>
public readonly record struct ManualPermanentResult(string Path, ManualPermanentStatus Status,
    ManualPermanentReason Reason, SkipReason? Detail = null, bool StopsBatch = false);

public sealed partial class WindowsScanner
{
    private static int activePermanentOperation;
    private bool isolatedPermanentFixture;

    // A caller-supplied read context is not authority to redirect the production temp scope.
    internal static WindowsScanner CreateIsolatedPermanentScanner(ScanProtectionContext fixture, TimeProvider clock) =>
        new(fixture, clock) { isolatedPermanentFixture = true };

    /// <summary>
    /// Attempts disposition on one original candidate from the latest complete folder inspection.
    /// The caller owns explicit local confirmation, its revocation token, and all batch policy.
    /// </summary>
    public Task<ManualPermanentResult> DeletePermanentManualAsync(ManualScanPlan plan, CleanItem item,
        CancellationToken cancellationToken = default) =>
        DeletePermanentManualAsync(plan, item, static commit => commit(), cancellationToken);

    internal Task<ManualPermanentResult> DeletePermanentManualAsync(ManualScanPlan plan, CleanItem item,
        ManualPermanentCommitGate commitGate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(commitGate);
        ManualPermanentResult Stop(ManualPermanentReason reason) =>
            new(item.FullPath, ManualPermanentStatus.NotProcessed, reason, StopsBatch: true);

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(Stop(ManualPermanentReason.Cancelled));

        ManualObservation observation;
        lock (ownerLock)
        {
            if (context is not null && !isolatedPermanentFixture ||
                manualObservation is not { Result: { } scan } matching || !ReferenceEquals(matching.Plan, plan) ||
                !scan.Items.Any(observed => ReferenceEquals(observed, item)))
                return Task.FromResult(Stop(ManualPermanentReason.InvalidObservation));
            observation = matching;
        }

        var prepared = observation.Plan;
        if (prepared.Request.Mode != CleanMode.General || item.Kind != CandidateKind.StaleUserTemporaryFile ||
            item.IsDirectory || item.InspectionReason is not null || !ReferenceEquals(item.Rule, prepared.Policy.Catalog.General))
            return Task.FromResult(new ManualPermanentResult(item.FullPath, ManualPermanentStatus.Rejected,
                ManualPermanentReason.Ineligible, item.InspectionReason));

        if (Interlocked.CompareExchange(ref activePermanentOperation, 1, 0) != 0)
            return Task.FromResult(Stop(ManualPermanentReason.Busy));

        // Unlike a background scan this worker is always awaited to completion: no WaitAsync
        // timeout/cancellation can detach a native call that has already been admitted.
        return Task.Run(() =>
        {
            try { return DeletePermanent(observation, item, commitGate, cancellationToken); }
            finally { Volatile.Write(ref activePermanentOperation, 0); }
        });
    }

    private ManualPermanentResult DeletePermanent(ManualObservation observation, CleanItem item,
        ManualPermanentCommitGate commitGate, CancellationToken token)
    {
        var plan = observation.Plan;
        const CleanMode mode = CleanMode.General;
        void Check() => token.ThrowIfCancellationRequested();
        ManualPermanentResult Rejected(ManualPermanentReason reason, SkipReason? detail = null, bool stop = false) =>
            new(item.FullPath, ManualPermanentStatus.Rejected, reason, detail, stop);
        ManualPermanentResult Indeterminate() =>
            new(item.FullPath, ManualPermanentStatus.Indeterminate, ManualPermanentReason.CompletionUnverified,
                StopsBatch: true);

        var accepted = false;
        var policyChanged = false;
        try
        {
            Check();
            if (!ScanPath.TryParse(item.FullPath, allowVolume: false, out var file) || file.Parts.Length < 2)
                return Rejected(ManualPermanentReason.Ineligible, SkipReason.AmbiguousPath);
            var parentPath = new ScanPath(Path.GetDirectoryName(file.Value)!, file.Parts[..^1]);
            var name = file.Parts[^1];
            var target = new PhysicalPath(item.Identity.VolumeId, file.Parts);
            var root = plan.Roots.SingleOrDefault(r => r.Target.Physical.Contains(target));
            if (root is null || root.Target.Physical.Parts.Length >= file.Parts.Length)
                return Rejected(ManualPermanentReason.InvalidObservation, stop: true);

            if (plan.CleanupPolicy is not { } baseline)
                return Rejected(ManualPermanentReason.PolicyUnavailable, SkipReason.SettingsUnavailable, stop: true);
            var initial = ReloadPermanentPolicy(plan, Check);
            policyChanged = !SameCleanupRevision(baseline.Catalog, initial.Catalog);
            RequireActionPolicy(initial.Policy, initial.Catalog?.Catalog);
            var environment = new ScanEnvironment(context, Check, scoped: true);
            using var parents = ManualRootAnchor.Open(environment, initial.Policy.Protection, parentPath,
                mode, Check, root.Target.VolumeRoot);
            var parent = parents.Leaf;
            if (!parent.FullPath.Equals(parentPath.Value, StringComparison.Ordinal))
                throw new ScanIoException(SkipReason.ObjectChanged);
            var selected = parents.Nodes[root.Target.Physical.Parts.Length];
            root.Target.Match(selected, Check);
            RequirePathPolicy(initial.Policy, parent, default);
            if (policyChanged)
                return Rejected(ManualPermanentReason.PolicyChanged, stop: true);

            // Target-specific read-only validation uses the scanner's original protection,
            // factory eligibility and snapshot checks. Do not lose a target's error in an
            // unrelated neighbor's omission, nor convert a sharing failure to "changed".
            RequireNoGit(parent, Check);
            using (var read = parent.Open(name, item.Identity.FileId, exactName: true))
                RequireSameTemporary(read, initial.Policy.Catalog, item);

            Check();
            using (var action = parent.OpenForPermanentDelete(name, item.Identity.FileId))
            {
                var latest = ReloadPermanentPolicy(plan, Check);
                policyChanged |= !SameCleanupRevision(initial.Catalog, latest.Catalog);
                RequireActionPolicy(latest.Policy, latest.Catalog?.Catalog);
                RequirePathPolicy(latest.Policy, parent, action.Initial.Attributes);
                if (policyChanged)
                    return Rejected(ManualPermanentReason.PolicyChanged, stop: true);

                RequireNoGit(parent, Check);
                root.Target.Match(selected, Check);
                RequireSameTemporary(action, latest.Policy.Catalog, item);
                Native.RequireManualDrive(file.Drive, item.Identity.VolumeId);
                var commit = PermanentCommit.Run(ownerLock, () => ReferenceEquals(observation, manualObservation),
                    token, commitGate, action.SetPermanentDisposition);
                if (commit == ManualPermanentReason.InvalidObservation)
                    return Rejected(commit, stop: true);
                if (commit != ManualPermanentReason.None)
                    return new(item.FullPath, ManualPermanentStatus.NotProcessed, commit,
                        commit == ManualPermanentReason.Cancelled ? SkipReason.Cancelled : null, StopsBatch: true);

                accepted = true;
            }

            // Only explicit name-not-found from the same verified parent after close is evidence.
            // Delete pending, denial, a replacement at this name or a changed chain are ambiguous.
            parent.GuardChain();
            try
            {
                using var stillPresent = parent.Open(name, exactName: true);
                return Indeterminate();
            }
            catch (ScanIoException ex) when (ex.NotFound)
            {
                parent.GuardChain();
                Native.RequireManualDrive(file.Drive, item.Identity.VolumeId);
                return new(item.FullPath, ManualPermanentStatus.Deleted, ManualPermanentReason.None);
            }

            void RequireActionPolicy(EffectiveScanPolicy current, DetectionCatalog? detection)
            {
                if (current.IsDisabled(mode) || detection is not null && !detection.ForMode(mode).Any(rule =>
                    ReferenceEquals(rule.FactoryRuleForVerification, current.Catalog.General)))
                    throw new ScanPolicyException(SkipReason.RuleDisabled);
                policyChanged |= !plan.Policy.SameAs(current) || plan.Catalog is not null &&
                    (detection is null || !SameDetectionPolicy(plan.Catalog, detection));
            }

            void RequirePathPolicy(EffectiveScanPolicy current, WindowsNode folder, FileAttributes attributes)
            {
                var protection = current.Protection;
                var reason = protection.CheckRoot(PhysicalPath.Of(folder), mode) ??
                    protection.CheckEntry(folder, new DirectoryEntry(name, item.Identity.FileId, attributes), mode);
                if (reason is { } rejected)
                    throw new ScanIoException(rejected);
            }
        }
        catch (OperationCanceledException) when (!accepted && token.IsCancellationRequested)
        {
            return new(item.FullPath, ManualPermanentStatus.NotProcessed, ManualPermanentReason.Cancelled,
                SkipReason.Cancelled, StopsBatch: true);
        }
        catch (ScanPolicyException ex)
        {
            if (accepted)
                return Indeterminate();
            var reason = ex.Reason switch
            {
                SkipReason.RuleDisabled => ManualPermanentReason.PolicyChanged,
                SkipReason.UnsupportedVolume => ManualPermanentReason.UnsupportedVolume,
                _ => ManualPermanentReason.PolicyUnavailable
            };
            return Rejected(reason, ex.Reason, stop: true);
        }
        catch (ScanIoException ex)
        {
            return accepted ? Indeterminate() : Rejected(IoFailure(ex), ex.Reason, policyChanged);
        }
        catch (PermanentDispositionException ex)
        {
            return new(item.FullPath, ManualPermanentStatus.Failed,
                IoFailure(ex.Error, ManualPermanentReason.NativeFailure), ex.Error.Reason);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or UnauthorizedAccessException
            or SecurityException)
        {
            return accepted ? Indeterminate() : Rejected(ManualPermanentReason.PolicyUnavailable, stop: true);
        }
    }

    private void RequireSameTemporary(WindowsNode live, ScanCatalog catalog, CleanItem original)
    {
        live.RequireUnnamedStream();
        if (ScanOperation.TemporaryFileOmission(live, clock, catalog) is { } omission)
            throw new ScanIoException(omission);
        live.GuardChain();
        live.RequireLiveFileIdentity();
        if (live.ReadStamp() != live.Initial || live.Identity != original.Identity ||
            !live.FullPath.Equals(original.FullPath, StringComparison.Ordinal) ||
            !ScanOperation.TemporarySnapshotOf(live, catalog).Equals(original.Snapshot, StringComparison.Ordinal))
            throw new ScanIoException(SkipReason.SnapshotChanged);
    }

    private static void RequireNoGit(WindowsNode parent, Action checkpoint)
    {
        for (var directory = parent; directory is not null; directory = directory.Parent)
        {
            checkpoint();
            try
            {
                using var metadata = LocalGitIndex.Probe(directory);
                if (metadata is null)
                    continue;
            }
            catch (ScanIoException)
            {
                // Inability to verify absence is also a protection refusal.
            }
            throw new ScanIoException(SkipReason.GitUnverified);
        }
    }

    private static ManualPermanentReason IoFailure(ScanIoException ex,
        ManualPermanentReason fallback = ManualPermanentReason.Unavailable) => ex switch
    {
        { NotFound: true } => ManualPermanentReason.Missing,
        { NativeError: 32 or 33 or 303 } or { Reason: SkipReason.OplockUnavailable } => ManualPermanentReason.Contended,
        { NativeError: 2 or 3 } => ManualPermanentReason.Missing,
        { Reason: SkipReason.AccessDenied } => ManualPermanentReason.AccessDenied,
        { NativeError: 267 } or { Reason: SkipReason.ObjectChanged or SkipReason.SnapshotChanged or SkipReason.NotOldEnough }
            => ManualPermanentReason.Changed,
        { Reason: SkipReason.ProtectedPath or SkipReason.UnsafeFile or SkipReason.ReparsePoint or SkipReason.GitMetadata
            or SkipReason.GitUnverified or SkipReason.OutsideRuleScope } => ManualPermanentReason.Protected,
        { Reason: SkipReason.UnsupportedVolume } => ManualPermanentReason.UnsupportedVolume,
        { Reason: SkipReason.InvalidRoot or SkipReason.AmbiguousPath or SkipReason.UnsupportedTemporaryName }
            => ManualPermanentReason.Ineligible,
        _ => fallback
    };
}

internal sealed class PermanentDispositionException(ScanIoException error) : Exception
{
    internal ScanIoException Error { get; } = error;
}

internal static unsafe partial class Native
{
    internal static void SetPermanentDisposition(SafeFileHandle target)
    {
        const int fileDispositionInfo = 4;
        byte deleteFile = 1; // FILE_DISPOSITION_INFO.DeleteFile is BOOLEAN (one byte).
        if (SetFileInformationByHandle(target, fileDispositionInfo, &deleteFile, sizeof(byte)) == 0)
            throw new PermanentDispositionException(Error(Marshal.GetLastPInvokeError()));
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetFileInformationByHandle(SafeFileHandle target, int informationClass, void* data, uint length);
}

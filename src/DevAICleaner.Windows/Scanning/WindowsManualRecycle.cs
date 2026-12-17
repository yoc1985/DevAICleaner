using System.Security;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.Recycle;

namespace DevAICleaner.Windows.Scanning;

internal enum ManualRecycleStatus
{
    NotProcessed, Rejected, Recycled, RefusedOriginalVerified, CancelledOriginalVerified, Indeterminate
}

internal readonly record struct ManualRecycleResult(string Path, ManualRecycleStatus Status,
    ManualPermanentReason Reason = ManualPermanentReason.None, SkipReason? Detail = null,
    string? ShellDetail = null, bool StopsBatch = false);

public sealed partial class WindowsScanner
{
    // The approved Shell path class is ordinary DOS syntax, not the extended-length class.
    private const int RecycleMaxPath = 259; // MAX_PATH includes the terminating nul.
    private static int activeManualRecycle;

    internal static SkipReason? RecycleReviewRefusal(CleanItem item)
    {
        if (item.IsDirectory || item.Kind != CandidateKind.StaleUserTemporaryFile ||
            !ReferenceEquals(item.Rule, ScanCatalog.Factory.General) || item.InspectionReason is not null)
            return item.InspectionReason ?? SkipReason.OutsideRuleScope;
        return TryRecyclePath(item.FullPath, out _) ? null : SkipReason.AmbiguousPath;
    }

    internal Task<ManualRecycleResult> RecycleManualAsync(ManualScanPlan plan, CleanItem item,
        ManualPermanentCommitGate commitGate, CancellationToken token) =>
        RecycleManualAsync(plan, item, commitGate, token, MoveManualFileToRecycleBinAsync);

    private static Task<RecycleResult> MoveManualFileToRecycleBinAsync(string path, Func<bool> approve,
        CancellationToken token) => new SafeRecycleBinService().MoveToRecycleBinAsync(path, approve, token);

    // Only the single-file transport is substitutable; observation, preflight and admission are real.
    internal Task<ManualRecycleResult> RecycleManualAsync(ManualScanPlan plan, CleanItem item,
        ManualPermanentCommitGate commitGate, CancellationToken token,
        Func<string, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(commitGate);
        ArgumentNullException.ThrowIfNull(transport);

        ManualRecycleResult Stop(ManualPermanentReason reason) =>
            new(item.FullPath, ManualRecycleStatus.NotProcessed, reason, StopsBatch: true);

        if (token.IsCancellationRequested)
            return Task.FromResult(Stop(ManualPermanentReason.Cancelled));

        ManualObservation observation;
        lock (ownerLock)
        {
            if (context is not null && !isolatedPermanentFixture ||
                manualObservation is not { Result: { } scan } matching || !ReferenceEquals(matching.Plan, plan) ||
                matching.Plan.Request.Scope != ManualScopeKind.Folders ||
                !scan.Items.Any(observed => ReferenceEquals(observed, item)))
                return Task.FromResult(Stop(ManualPermanentReason.InvalidObservation));
            observation = matching;
        }

        var refusal = RecycleReviewRefusal(item);
        if (refusal is not null || observation.Plan.Request.Mode != CleanMode.General)
            return Task.FromResult(new ManualRecycleResult(item.FullPath, ManualRecycleStatus.Rejected,
                ManualPermanentReason.Ineligible, refusal));
        return RunSerializedManualRecycleAsync(item.FullPath,
            () => RecycleObservedAsync(observation, item, commitGate, token, transport));
    }

    private static Task<ManualRecycleResult> RunSerializedManualRecycleAsync(string path,
        Func<Task<ManualRecycleResult>> operation)
    {
        if (Interlocked.CompareExchange(ref activeManualRecycle, 1, 0) != 0)
            return Task.FromResult(new ManualRecycleResult(path, ManualRecycleStatus.NotProcessed,
                ManualPermanentReason.Busy, StopsBatch: true));

        // Never start Shell work on the WPF dispatcher. No cancellation/timeout can detach
        // this worker: the transport owns the STA and must report a settled native operation.
        return Task.Run(async () =>
        {
            try { return await operation().ConfigureAwait(false); }
            finally { Volatile.Write(ref activeManualRecycle, 0); }
        });
    }

    private Task<ManualRecycleResult> RecycleObservedAsync(ManualObservation observation, CleanItem item,
        ManualPermanentCommitGate commitGate, CancellationToken token,
        Func<string, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        var plan = observation.Plan;
        const CleanMode mode = CleanMode.General;
        ManualRecycleResult Stop(ManualPermanentReason reason) =>
            new(item.FullPath, ManualRecycleStatus.NotProcessed, reason, StopsBatch: true);
        ManualRecycleResult Reject(ManualPermanentReason reason, SkipReason? detail = null, bool stop = false) =>
            new(item.FullPath, ManualRecycleStatus.Rejected, reason, detail, StopsBatch: stop);
        if (!TryRecyclePath(item.FullPath, out var file))
            return Task.FromResult(Reject(ManualPermanentReason.Ineligible, SkipReason.AmbiguousPath));
        var target = new PhysicalPath(item.Identity.VolumeId, file.Parts);
        var root = plan.Roots.SingleOrDefault(r => r.Target.Physical.Contains(target));
        if (root is null || root.Target.Physical.Parts.Length >= file.Parts.Length)
            return Task.FromResult(Stop(ManualPermanentReason.InvalidObservation));
        var parentPath = new ScanPath(Path.GetDirectoryName(file.Value)!, file.Parts[..^1]);
        var name = file.Parts[^1];

        if (ValidateForHandoff() is { } preflight)
            return Task.FromResult(preflight);
        lock (ownerLock)
            if (!ReferenceEquals(observation, manualObservation))
                return Task.FromResult(Stop(ManualPermanentReason.InvalidObservation));
        if (token.IsCancellationRequested)
            return Task.FromResult(Stop(ManualPermanentReason.Cancelled));
        return SettleManualFileRecycleAsync(file.Value, token, AdmitAtPreDelete, OriginalStillVerified, transport);

        ManualRecycleResult? AdmitAtPreDelete()
        {
            if (ValidateForHandoff() is { } rejection)
                return rejection;

            // Only here, in the immediate native PreDeleteItem callback, can this
            // no-op authorize returning S_OK. It is not approval to queue Shell work.
            // The dispatcher may wait for its authority turn. PermanentCommit takes
            // ownerLock *inside* that turn for the observation/token check only.
            var decision = PermanentCommit.Run(ownerLock, () => ReferenceEquals(observation, manualObservation),
                token, commitGate, static () => { });
            return decision == ManualPermanentReason.None ? null : Stop(decision);
        }

        ManualRecycleResult? ValidateForHandoff()
        {
            void Check() => token.ThrowIfCancellationRequested();
            try
            {
                Check();
                if (plan.CleanupPolicy is not { } baseline)
                    return Reject(ManualPermanentReason.PolicyUnavailable, SkipReason.SettingsUnavailable, stop: true);
                var (policy, snapshot) = ReloadPermanentPolicy(plan, Check);
                var detection = snapshot?.Catalog;
                if (policy.IsDisabled(mode) || detection is not null && !detection.ForMode(mode).Any(rule =>
                    ReferenceEquals(rule.FactoryRuleForVerification, policy.Catalog.General)))
                    return Reject(ManualPermanentReason.PolicyChanged, SkipReason.RuleDisabled, stop: true);
                if (!SameCleanupRevision(baseline.Catalog, snapshot) || !plan.Policy.SameAs(policy) ||
                    plan.Catalog is not null && (detection is null || !SameDetectionPolicy(plan.Catalog, detection)))
                    return Reject(ManualPermanentReason.PolicyChanged, stop: true);
                ReadOriginal(policy, Check, checkCurrentProtections: true);
                Check();
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return Stop(ManualPermanentReason.Cancelled);
            }
            catch (ScanPolicyException ex)
            {
                return Reject(ex.Reason == SkipReason.UnsupportedVolume
                    ? ManualPermanentReason.UnsupportedVolume : ManualPermanentReason.PolicyUnavailable, ex.Reason, stop: true);
            }
            catch (ScanIoException ex) { return Reject(IoFailure(ex), ex.Reason); }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                return Reject(ManualPermanentReason.PolicyUnavailable, stop: true);
            }
        }

        bool OriginalStillVerified()
        {
            // Cancellation/invalidation stops admission, not this read-only check.
            // It uses the original anchors and snapshot, never reopens for mutation.
            try
            {
                ReadOriginal(plan.Policy, static () => { }, checkCurrentProtections: false);
                return true;
            }
            catch (Exception ex) when (ex is ScanIoException or ScanPolicyException || IsReadFailure(ex)) { return false; }
        }

        void ReadOriginal(EffectiveScanPolicy policy, Action check, bool checkCurrentProtections)
        {
            var environment = new ScanEnvironment(context, check, scoped: true);
            using var parents = ManualRootAnchor.Open(environment, policy.Protection, parentPath,
                mode, check, root.Target.VolumeRoot);
            var parent = parents.Leaf;
            if (!parent.FullPath.Equals(parentPath.Value, StringComparison.Ordinal))
                throw new ScanIoException(SkipReason.ObjectChanged);
            var selected = parents.Nodes[root.Target.Physical.Parts.Length];
            root.Target.Match(selected, check);
            if (checkCurrentProtections)
                RequireNoGit(parent, check);
            using var read = parent.Open(name, item.Identity.FileId, exactName: true);
            if (checkCurrentProtections &&
                (policy.Protection.CheckRoot(PhysicalPath.Of(parent), mode) ??
                    policy.Protection.CheckEntry(parent, new DirectoryEntry(name, item.Identity.FileId, read.Initial.Attributes),
                        mode)) is { } rejection)
                throw new ScanIoException(rejection);
            RequireSameTemporary(read, policy.Catalog, item);
            Native.RequireManualDrive(file.Drive, item.Identity.VolumeId);
        }
    }

    // Transport and receipt handling are common; neither validator can grant authority to the other.
    private static async Task<ManualRecycleResult> SettleManualFileRecycleAsync(string path, CancellationToken token,
        Func<ManualRecycleResult?> admitAtPreDelete, Func<bool> originalStillVerified,
        Func<string, Func<bool>, CancellationToken, Task<RecycleResult>> transport)
    {
        const int unused = 0, checking = 1, admitted = 2, refused = 3, closed = 4;
        var state = unused;
        ManualRecycleResult? admissionRefusal = null;
        int settled;
        RecycleResult native;
        try { native = await transport(path, Approve, token).ConfigureAwait(false); }
        catch (Exception) { return Unknown(); } // Failure is not proof of no mutation.
        finally { settled = Interlocked.Exchange(ref state, closed); }

        return native.Status switch
        {
            // A late stop never discards a valid receipt for the item already committed.
            RecycleStatus.Recycled when settled == admitted => new(path, ManualRecycleStatus.Recycled,
                StopsBatch: token.IsCancellationRequested),
            RecycleStatus.Refused when settled == unused => originalStillVerified()
                ? new(path, ManualRecycleStatus.RefusedOriginalVerified, ShellDetail: native.Detail,
                    StopsBatch: token.IsCancellationRequested)
                : Unknown(native.Detail),
            RecycleStatus.Cancelled => CancelledAfterSettlement(native.Detail),
            RecycleStatus.AdmissionRefused when settled == refused => admissionRefusal is
                { Reason: not ManualPermanentReason.Cancelled } refusal ? refusal : CancelledAfterSettlement(native.Detail),
            RecycleStatus.AdmissionRefused when settled == unused && token.IsCancellationRequested =>
                CancelledAfterSettlement(native.Detail),
            _ => Unknown(native.Detail)
        };

        bool Approve()
        {
            if (Interlocked.CompareExchange(ref state, checking, unused) != unused)
                return false;
            if ((admissionRefusal = admitAtPreDelete()) is not null)
            {
                Interlocked.CompareExchange(ref state, refused, checking);
                return false;
            }
            return Interlocked.CompareExchange(ref state, admitted, checking) == checking;
        }

        ManualRecycleResult CancelledAfterSettlement(string? detail) => originalStillVerified()
            ? new(path, ManualRecycleStatus.CancelledOriginalVerified, ManualPermanentReason.Cancelled,
                ShellDetail: detail, StopsBatch: true)
            : Unknown(detail);

        ManualRecycleResult Unknown(string? detail = null) =>
            new(path, ManualRecycleStatus.Indeterminate, ShellDetail: detail, StopsBatch: true);
    }

    private static bool IsReadFailure(Exception error) =>
        error is IOException or ArgumentException or JsonException or UnauthorizedAccessException or SecurityException;

    private static bool TryRecyclePath(string path, out ScanPath file) =>
        ScanPath.TryParse(path, allowVolume: false, out file) && file.Parts.Length >= 2 &&
        path.Length <= RecycleMaxPath && path.Equals(file.Value, StringComparison.Ordinal);
}

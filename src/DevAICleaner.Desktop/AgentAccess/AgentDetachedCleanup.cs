using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal readonly record struct DetachedSubmitGrant(int RootSlot, CleanupAction Action, TimeSpan Lifetime);

internal sealed partial class AgentAccessService
{
    private sealed class DetachedCleanup(IDisposable scope, ScanSettings settings, TimeProvider clock,
        ImmutableDictionary<CleanupRootBinding, object> keys,
        ImmutableDictionary<(CleanupRootBinding, CleanupAction), CleanupSourceGrant> grants)
    {
        internal readonly AgentCleanupRequests Requests = new(clock);
        internal readonly IDisposable Scope = scope;
        internal readonly ScanSettings Settings = settings;
        internal readonly ImmutableDictionary<CleanupRootBinding, object> Keys = keys;
        internal readonly ImmutableDictionary<(CleanupRootBinding, CleanupAction), CleanupSourceGrant> Grants = grants;
        private Retained? projectedResult;
        private ImmutableDictionary<OpaqueId, CleanupSourceCandidate> candidates =
            ImmutableDictionary<OpaqueId, CleanupSourceCandidate>.Empty;

        internal ImmutableDictionary<OpaqueId, CleanupSourceCandidate> Project(Retained result)
        {
            if (ReferenceEquals(projectedResult, result))
                return candidates;
            var slots = Keys.ToDictionary(entry => entry.Value, entry => entry.Key, ReferenceEqualityComparer.Instance);
            var observed = ImmutableDictionary.CreateBuilder<OpaqueId, CleanupSourceCandidate>();
            foreach (var item in result.Items)
                if (item.Provenance is { Original: { IsDirectory: false, InspectionReason: null,
                        Kind: CandidateKind.StaleUserTemporaryFile, Rule.Id: "user_temp_files" } } evidence
                    && item.Public is { Rule: CandidateRule.UserTempFiles, Reason: CandidateReason.StaleTemporaryFile }
                    && slots.TryGetValue(evidence.RootKey, out var root))
                    observed.Add(item.Public.Id, new(item.Public.Id, result, root, evidence));
            candidates = observed.ToImmutable();
            projectedResult = result;
            return candidates;
        }

        internal void ForgetResult()
        {
            Requests.Invalidate();
            projectedResult = null;
            candidates = ImmutableDictionary<OpaqueId, CleanupSourceCandidate>.Empty;
        }
    }

    // Detached owner seam. No production issuer, UI, or transport route calls this.
    // A native read binding is necessary, but it does not itself issue a submit grant.
    internal bool SetDetachedSubmitGrants(IDisposable binding, ImmutableArray<DetachedSubmitGrant> grants)
    {
        dispatcher.VerifyAccess();
        return active is { } a && CommitLive(a, false, () =>
        {
            if (a.Phase != AccessPhase.Connected || !preferencesAvailable || a.Scope is null
                || !ReferenceEquals(a.Scope, binding) || grants.IsDefault || grants.Length > a.Roots.Length * 2)
                return false;
            if (grants.IsEmpty)
            {
                ForgetDetachedGrants(a);
                return true;
            }
            if (TryReadDetachedSettings() is not { } settings)
                return false;
            var issued = clock.GetTimestamp();
            var slots = new Dictionary<int, CleanupRootBinding>();
            var keys = ImmutableDictionary.CreateBuilder<CleanupRootBinding, object>();
            var distinctKeys = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var declarations = ImmutableDictionary.CreateBuilder<(CleanupRootBinding, CleanupAction), CleanupSourceGrant>();
            foreach (var grant in grants)
            {
                if ((uint)grant.RootSlot >= (uint)a.Roots.Length || !Enum.IsDefined(grant.Action)
                    || grant.Lifetime <= TimeSpan.Zero)
                    return false;
                if (!slots.TryGetValue(grant.RootSlot, out var root))
                {
                    if (scanner.ReadBoundRootKey(binding, grant.RootSlot) is not { } key || !distinctKeys.Add(key))
                        return false;
                    root = new(binding, grant.RootSlot);
                    slots.Add(grant.RootSlot, root);
                    keys.Add(root, key);
                }
                if (!declarations.TryAdd((root, grant.Action), new(a, binding, root, grant.Action, new(issued, grant.Lifetime))))
                    return false;
            }
            ForgetDetachedGrants(a);
            a.DetachedCleanup = new(binding, settings, clock, keys.ToImmutable(), declarations.ToImmutable());
            return true;
        });
    }

    internal async Task<CleanupReceipt?> SubmitDetachedCleanupAsync(CleanupSubmission submission, CancellationToken token)
    {
        dispatcher.VerifyAccess();
        if (active is not { DetachedCleanup: { } local } a || token.IsCancellationRequested)
            return null;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(a.Token, token);
        var (ticket, validation) = CommitLive<(AgentCleanupRequests.Preparation?, Task<ScanScopeStatus>?)>(a, default, () =>
        {
            var prepared = local.Requests.Prepare(ReadDetachedFacts(a, local), submission);
            return prepared is null ? default : (prepared, BeginValidation(a, stop.Token));
        });
        if (ticket is null || validation is null)
            return null;

        ScanScopeStatus status;
        try { status = await validation.WaitAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { status = ScanScopeStatus.Cancelled; }
        catch (Exception) { status = ScanScopeStatus.Stale; }

        try
        {
            // Return through the original attempt even on caller cancellation, to settle only its ticket.
            return await OnLive<CleanupReceipt?>(a, null, () =>
            {
                var facts = !stop.IsCancellationRequested && status == ScanScopeStatus.Success
                    ? ReadDetachedFacts(a, local) : null;
                return local.Requests.Publish(ticket, facts, status, facts is not null ? NewId() : default, token);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    }

    internal CleanupReceipt? ReadDetachedCleanupReceipt(OpaqueId requestId)
    {
        dispatcher.VerifyAccess();
        if (active is not { DetachedCleanup: { } local } a)
            return null;
        return CommitLive<CleanupReceipt?>(a, null, () =>
            local.Requests.ReadPending(ReadDetachedFacts(a, local)) is { } receipt && receipt.RequestId == requestId
                ? receipt : null);
    }

    internal DetachedCleanupRejectionDecision? PrepareDetachedRejection()
    {
        dispatcher.VerifyAccess();
        if (active is not { DetachedCleanup: { } local } a)
            return null;
        return CommitLive<DetachedCleanupRejectionDecision?>(a, null, () =>
            local.Requests.ReadRejectionDecision(ReadDetachedFacts(a, local)));
    }

    internal bool RejectDetachedCleanup(DetachedCleanupRejectionDecision? decision, CancellationToken token)
    {
        dispatcher.VerifyAccess();
        if (active is not { DetachedCleanup: { } local } a || token.IsCancellationRequested)
            return false;
        return CommitLive(a, false, () =>
        {
            var facts = ReadDetachedFacts(a, local);
            return ReferenceEquals(active, a) && ReferenceEquals(a.DetachedCleanup, local)
                && a.Lifetime.Terminal is null && local.Requests.TryReject(facts, decision, token);
        });
    }

    internal DetachedCleanupRejection? ReadDetachedCleanupRejection(OpaqueId requestId)
    {
        dispatcher.VerifyAccess();
        if (active is not { DetachedCleanup: { } local } a)
            return null;
        return CommitLive<DetachedCleanupRejection?>(a, null, () =>
            local.Requests.ReadRejection(ReadDetachedFacts(a, local), requestId));
    }

    private CleanupRequestFacts? ReadDetachedFacts(Attempt a, DetachedCleanup local)
    {
        if (!ReferenceEquals(a.DetachedCleanup, local) || !ReferenceEquals(a.Scope, local.Scope)
            || !preferencesAvailable || CurrentHistoricalResult(a) is not { } result
            || TryReadDetachedSettings() is not { } current
            || !local.Settings.DisabledRuleIds.SequenceEqual(current.DisabledRuleIds)
            || !local.Settings.ProtectedPaths.SequenceEqual(current.ProtectedPaths))
            return null;
        foreach (var (root, key) in local.Keys)
            if (!ReferenceEquals(scanner.ReadBoundRootKey(local.Scope, root.Slot), key))
                return null;

        // The native binding identifies its immutable bound policy, not current validation.
        // The scanner enforces its own lifetime above; the session window is a conservative host cap.
        var session = new CleanupWindow(a.Started, WindowsScanner.ScopeLifetime);
        return new(a, result, local.Scope, local.Scope, local, result.Summary.ScanId, true, true,
            session, new(result.Completed, Limits.ResultLifetime), session, local.Project(result), local.Grants);
    }

    private ScanSettings? TryReadDetachedSettings()
    {
        try { return GetSettings(); }
        catch (Exception) { return null; }
    }

    private static void ForgetDetachedGrants(Attempt a)
    {
        a.DetachedCleanup?.ForgetResult();
        a.DetachedCleanup = null;
    }
}

using System.Collections.Immutable;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal readonly record struct CleanupWindow(long Started, TimeSpan Lifetime);
internal sealed class CleanupRootBinding(object scope, int slot)
{
    internal object Scope { get; } = scope;
    internal int Slot { get; } = slot;
}

// Observations and grants are identity tokens: immutable dictionaries must retain a
// replacement even when it carries the same values as the previous instance.
internal sealed class CleanupSourceCandidate(OpaqueId id, object scan, CleanupRootBinding root, object evidence)
{
    internal OpaqueId Id { get; } = id;
    internal object Scan { get; } = scan;
    internal CleanupRootBinding Root { get; } = root;
    internal object Evidence { get; } = evidence;
}

internal sealed class CleanupSourceGrant(object owner, object policy, CleanupRootBinding root, CleanupAction action,
    CleanupWindow window)
{
    internal object Owner { get; } = owner;
    internal object Policy { get; } = policy;
    internal CleanupRootBinding Root { get; } = root;
    internal CleanupAction Action { get; } = action;
    internal CleanupWindow Window { get; } = window;
}
internal sealed record CleanupRequestFacts(object Owner, object Scan, object Scope, object Policy, object GrantRevision,
    OpaqueId ScanId, bool Connected, bool Complete, CleanupWindow SessionWindow, CleanupWindow ScanWindow,
    CleanupWindow ScopeWindow, ImmutableDictionary<OpaqueId, CleanupSourceCandidate> Candidates,
    ImmutableDictionary<(CleanupRootBinding, CleanupAction), CleanupSourceGrant> Grants);

internal sealed record DetachedCleanupRejectionDecision(object Identity, CleanupAction Action,
    ImmutableArray<OpaqueId> CandidateIds);
internal enum DetachedRejectionState { NotProcessed }
internal enum DetachedRejectionReason { OwnerRejected }
internal readonly record struct DetachedCleanupRejectionRow(OpaqueId CandidateId, DetachedRejectionState State,
    DetachedRejectionReason Reason);
internal sealed record DetachedCleanupRejection(OpaqueId RequestId, CleanupAction Action,
    ImmutableArray<DetachedCleanupRejectionRow> Rows);

/// <summary>Detached receipt and rejection state. Calls must be serialized under the owning attempt.</summary>
internal sealed class AgentCleanupRequests(TimeProvider clock)
{
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);

    internal sealed class Preparation;
    private readonly record struct Proof(CleanupSourceCandidate Candidate, CleanupSourceGrant Grant);
    private sealed record Captured(Preparation Ticket, CleanupRequestFacts Facts, CleanupSubmission Call,
        CleanupWindow RequestWindow, ImmutableArray<Proof> Proofs);
    private sealed record Recorded(Captured Capture, CleanupReceipt Receipt)
    {
        // Local reference identity only. It carries none of the receipt or captured authority.
        internal object RejectionIdentity { get; } = new();
        internal DetachedCleanupRejection? Rejection { get; set; }
    }
    private Captured? preparing;
    private Recorded? recorded;

    internal Preparation? Prepare(CleanupRequestFacts? facts, CleanupSubmission call)
    {
        var now = clock.GetTimestamp();
        Prune(facts, now);
        if (preparing is not null || recorded is not null || !CleanupRequestContract.IsValid(call)
            || facts is null || !IsEligible(facts, call.ScanId, now))
            return null;

        var proofs = new List<Proof>(call.CandidateIds.Length);
        foreach (var id in call.CandidateIds)
        {
            if (!TryResolve(facts, id, call.Action, now, out var proof))
                return null;
            proofs.Add(proof);
        }

        var ticket = new Preparation();
        preparing = new(ticket, facts, call, new(now, RequestLifetime), [.. proofs]);
        return ticket;
    }

    // The local host supplies a fresh receipt ID; it never comes from the request.
    internal CleanupReceipt? Publish(Preparation ticket, CleanupRequestFacts? facts, ScanScopeStatus validation,
        OpaqueId receiptId, CancellationToken callerCancellation = default)
    {
        if (preparing is not { } captured || !ReferenceEquals(captured.Ticket, ticket))
            return null;
        preparing = null; // A completion can consume only its own preparation, once.
        if (validation != ScanScopeStatus.Success || !ContractValidation.IsId(receiptId.Value)
            || !IsCurrent(captured, facts, clock.GetTimestamp()))
            return null;

        var accepted = new Recorded(captured, new CleanupReceipt(receiptId));
        // The owner serializes publication. Check the caller token at the decision point,
        // after reconstructing and checking the proof, with no callbacks before the write.
        if (callerCancellation.IsCancellationRequested)
            return null;
        recorded = accepted;
        return accepted.Receipt;
    }

    internal CleanupReceipt? ReadPending(CleanupRequestFacts? facts)
    {
        Prune(facts, clock.GetTimestamp());
        return recorded is { Rejection: null } pending ? pending.Receipt : null;
    }

    internal DetachedCleanupRejectionDecision? ReadRejectionDecision(CleanupRequestFacts? facts)
    {
        if (recorded is null)
            return null;

        Prune(facts, clock.GetTimestamp());
        return recorded is { Rejection: null } current
            ? new(current.RejectionIdentity, current.Capture.Call.Action,
                [.. current.Capture.Proofs.Select(proof => proof.Candidate.Id)])
            : null;
    }

    internal bool TryReject(CleanupRequestFacts? facts, DetachedCleanupRejectionDecision? decision,
        CancellationToken callerCancellation)
    {
        if (recorded is not { Rejection: null } current || decision is null
            || !ReferenceEquals(current.RejectionIdentity, decision.Identity))
            return false;

        var capture = current.Capture;
        if (decision.Action != capture.Call.Action || decision.CandidateIds.IsDefault
            || decision.CandidateIds.Length != capture.Proofs.Length)
            return false;
        for (var i = 0; i < capture.Proofs.Length; i++)
            if (decision.CandidateIds[i] != capture.Proofs[i].Candidate.Id)
                return false;

        var rejection = new DetachedCleanupRejection(current.Receipt.RequestId, capture.Call.Action,
            [.. capture.Proofs.Select(proof => new DetachedCleanupRejectionRow(proof.Candidate.Id,
                DetachedRejectionState.NotProcessed, DetachedRejectionReason.OwnerRejected))]);
        var stillCurrent = IsCurrent(capture, facts, clock.GetTimestamp());
        // Only this record may be invalidated or settled, with no callbacks after the final checks.
        if (!ReferenceEquals(recorded, current) || current.Rejection is not null || callerCancellation.IsCancellationRequested)
            return false;
        if (!stillCurrent)
        {
            recorded = null;
            return false;
        }

        current.Rejection = rejection;
        return true;
    }

    internal DetachedCleanupRejection? ReadRejection(CleanupRequestFacts? facts, OpaqueId requestId)
    {
        Prune(facts, clock.GetTimestamp());
        return recorded?.Rejection is { } rejection && rejection.RequestId == requestId ? rejection : null;
    }

    internal void Invalidate()
    {
        preparing = null;
        recorded = null;
    }

    private void Prune(CleanupRequestFacts? facts, long now)
    {
        if (preparing is { } capture && !IsCurrent(capture, facts, now))
            preparing = null;
        if (recorded is { } current && !IsCurrent(current.Capture, facts, now))
            recorded = null;
    }

    private bool IsCurrent(Captured captured, CleanupRequestFacts? facts, long now)
    {
        var before = captured.Facts;
        if (facts is null || !IsEligible(facts, captured.Call.ScanId, now) || !IsOpen(captured.RequestWindow, now)
            || !ReferenceEquals(before.Owner, facts.Owner) || !ReferenceEquals(before.Scan, facts.Scan)
            || !ReferenceEquals(before.Scope, facts.Scope) || !ReferenceEquals(before.Policy, facts.Policy)
            || !ReferenceEquals(before.GrantRevision, facts.GrantRevision)
            || before.SessionWindow != facts.SessionWindow || before.ScanWindow != facts.ScanWindow
            || before.ScopeWindow != facts.ScopeWindow)
            return false;
        foreach (var original in captured.Proofs)
            if (!TryResolve(facts, original.Candidate.Id, captured.Call.Action, now, out var current)
                || !ReferenceEquals(original.Candidate, current.Candidate) || !ReferenceEquals(original.Grant, current.Grant))
                return false;
        return true;
    }

    private bool IsEligible(CleanupRequestFacts facts, OpaqueId scanId, long now) =>
        facts.Connected && facts.Complete && facts.ScanId == scanId
        && facts.Owner is not null && facts.Scan is not null && facts.Scope is not null
        && facts.Policy is not null && facts.GrantRevision is not null
        && facts.Candidates is { Count: > 0 and <= Limits.Candidates }
        && facts.Grants is { Count: > 0 and <= Limits.SharedRoots * 2 }
        && IsOpen(facts.SessionWindow, now) && IsOpen(facts.ScanWindow, now) && IsOpen(facts.ScopeWindow, now);

    private bool TryResolve(CleanupRequestFacts facts, OpaqueId id, CleanupAction action, long now, out Proof proof)
    {
        proof = default;
        if (!facts.Candidates.TryGetValue(id, out var candidate) || candidate is not { Root: { } root, Evidence: not null }
            || candidate.Id != id || !ReferenceEquals(candidate.Scan, facts.Scan)
            || !ReferenceEquals(root.Scope, facts.Scope) || root.Slot is < 0 or >= Limits.SharedRoots
            || !facts.Grants.TryGetValue((root, action), out var grant) || grant is null
            || !ReferenceEquals(grant.Root, root) || grant.Action != action
            || !ReferenceEquals(grant.Owner, facts.Owner) || !ReferenceEquals(grant.Policy, facts.Policy)
            || !IsOpen(grant.Window, now))
            return false;
        proof = new(candidate, grant);
        return true;
    }

    private bool IsOpen(CleanupWindow window, long now)
    {
        var elapsed = clock.GetElapsedTime(window.Started, now);
        return elapsed >= TimeSpan.Zero && elapsed < window.Lifetime;
    }
}

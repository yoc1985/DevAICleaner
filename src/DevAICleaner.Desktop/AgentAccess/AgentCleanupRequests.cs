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

/// <summary>Local receipt state only. The future host must serialize calls under the owning attempt.</summary>
internal sealed class AgentCleanupRequests(TimeProvider clock)
{
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);

    internal sealed class Preparation;
    private readonly record struct Proof(CleanupSourceCandidate Candidate, CleanupSourceGrant Grant);
    private sealed record Captured(Preparation Ticket, CleanupRequestFacts Facts, CleanupSubmission Call,
        CleanupWindow RequestWindow, ImmutableArray<Proof> Proofs);
    private sealed record Recorded(Captured Capture, CleanupReceipt Receipt);
    private Captured? preparing;
    private Recorded? pending;

    internal Preparation? Prepare(CleanupRequestFacts? facts, CleanupSubmission call)
    {
        var now = clock.GetTimestamp();
        Prune(facts, now);
        if (preparing is not null || pending is not null || !CleanupRequestContract.IsValid(call)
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
        pending = accepted;
        return accepted.Receipt;
    }

    internal CleanupReceipt? ReadPending(CleanupRequestFacts? facts)
    {
        Prune(facts, clock.GetTimestamp());
        return pending?.Receipt;
    }

    internal void Invalidate()
    {
        preparing = null;
        pending = null;
    }

    private void Prune(CleanupRequestFacts? facts, long now)
    {
        if (preparing is { } capture && !IsCurrent(capture, facts, now))
            preparing = null;
        if (pending is { } current && !IsCurrent(current.Capture, facts, now))
            pending = null;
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

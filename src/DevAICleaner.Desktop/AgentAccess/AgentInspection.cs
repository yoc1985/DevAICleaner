using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed partial class AgentAccessService
{
    private static readonly ScanLimits AgentLimits = new(Limits.VisitedEntries, Limits.Candidates, Limits.ScanTime);

    private sealed class TechJob(OpaqueId id, long started, CancellationTokenSource stop) : IProgress<ScanProgress>
    {
        private int visited;
        internal OpaqueId Id { get; } = id;
        internal long Started { get; } = started;
        internal CancellationTokenSource Stop { get; } = stop;
        internal Task? Cancellation;
        internal bool CancelRequested => Cancellation is not null;
        internal int Visited => Volatile.Read(ref visited);
        public void Report(ScanProgress value) =>
            Volatile.Write(ref visited, Math.Clamp(value.EntriesVisited, 0, Limits.VisitedEntries));
    }

    private sealed record Observation(Candidate Public, AgentItem Local, AgentCandidateProvenance? Provenance);

    private sealed class Retained(OpaqueId id, long completed, ScanState state, int visited, int omitted,
        ImmutableArray<Observation> items, IDisposable? evidenceBinding)
    {
        internal readonly Scan Summary = new(id, state, visited, items.Length, omitted);
        internal readonly long Completed = completed;
        internal readonly ImmutableArray<Observation> Items = items;
        internal readonly IDisposable? EvidenceBinding = evidenceBinding;
        internal readonly Dictionary<OpaqueId, Observation> ById = items.ToDictionary(i => i.Public.Id);
        internal readonly HashSet<OpaqueId> Submitted = [];
        internal readonly Dictionary<OpaqueId, int> Cursors = [];
        internal readonly Dictionary<int, OpaqueId> CursorForOffset = [];
    }

    private sealed record LocalProposal(OpaqueId Id, long Started, TimeSpan Lifetime, ImmutableArray<AgentItem> Items);
    private readonly record struct Admission(ErrorCode? Error = null, Task<ScanScopeStatus>? Validation = null,
        bool RateLimited = false);
    private readonly record struct Reply(IResult? Result = null, ErrorCode? Error = null, bool Stop = false);
    private static Reply Fail(ErrorCode code, bool stop = false) => new(Error: code, Stop: stop);

    private Admission Admit(Attempt a, IArguments args, CancellationToken token)
    {
        if (!IsLive(a) || a.Phase != AccessPhase.Connected || token.IsCancellationRequested)
            return new(ErrorCode.ACCESS_DENIED);

        var now = clock.GetTimestamp();
        while (a.Requests.TryPeek(out var oldest) && clock.GetElapsedTime(oldest, now) >= Limits.RequestWindow)
            a.Requests.Dequeue();
        if (a.Requests.Count >= Limits.RequestsPerWindow)
            return new(ErrorCode.LIMIT_EXCEEDED, RateLimited: true);
        a.Requests.Enqueue(now);
        ExpireObservations(a);

        // The outstanding scoped scan owns the one read slot. It performs its own initial and final
        // validation. While it runs, only liveness, a bounded visit count and cancellation are
        // available, never candidate observations or cached metadata.
        if (a.Job is not null)
            return new();
        return new(Validation: BeginValidation(a, token));
    }

    private Reply ReplyFor(Attempt a, IArguments args, Admission admission, ScanScopeStatus validation)
    {
        if (admission.Error is { } error)
            return Fail(error, admission.RateLimited || error == ErrorCode.ACCESS_DENIED);

        ExpireObservations(a);
        if (admission.Validation is not null && validation != ScanScopeStatus.Success)
        {
            if (validation is not (ScanScopeStatus.Busy or ScanScopeStatus.TimeBudgetExceeded))
                return Fail(ErrorCode.STALE_SCAN, stop: true);
            if (a.Review is not null)
                CloseReview();
            return Fail(ErrorCode.LIMIT_EXCEEDED);
        }

        if (a.Job is { } job)
        {
            return args switch
            {
                ScanStatusArgs query when query.ScanId == job.Id => ReadRunningStatus(job),
                CancelScanArgs request when request.ScanId == job.Id => Cancel(job),
                ScanStatusArgs or ListCandidatesArgs or CancelScanArgs or PrepareCleanupArgs
                    when TargetScan(args) != job.Id => Fail(ErrorCode.STALE_SCAN),
                _ => Fail(ErrorCode.LIMIT_EXCEEDED)
            };
        }

        // An in-flight job might have finished after admission, which skipped validation.
        // Do not fall through to observations based on that new result.
        if (admission.Validation is null)
            return Fail(ErrorCode.LIMIT_EXCEEDED);

        if (args is ListRootsArgs)
            return new(new ListRootsResult([.. a.Roots.Select(r => r.Public)]));
        if (args is StartScanArgs start)
            return Start(a, start);
        if (a.Result is not { } result || TargetScan(args) != result.Summary.ScanId)
            return Fail(ErrorCode.STALE_SCAN);
        return args switch
        {
            ScanStatusArgs => new(new ScanStatusResult(result.Summary)),
            CancelScanArgs => new(new CancelScanResult(false)),
            ListCandidatesArgs list => Page(result, list.Cursor),
            PrepareCleanupArgs prepare => Propose(a, result, prepare),
            _ => Fail(ErrorCode.INVALID_ARGUMENT)
        };
    }

    private static OpaqueId TargetScan(IArguments args) => args switch
    {
        ScanStatusArgs a => a.ScanId,
        ListCandidatesArgs a => a.ScanId,
        CancelScanArgs a => a.ScanId,
        PrepareCleanupArgs a => a.ScanId,
        _ => default
    };

    private Reply ReadRunningStatus(TechJob job)
    {
        var state = job.CancelRequested ? ScanState.Cancelled : clock.GetElapsedTime(job.Started) >= Limits.ScanTime
            ? ScanState.Partial : ScanState.Running;
        return new(new ScanStatusResult(new(job.Id, state, state == ScanState.Running ? job.Visited : 0, 0, 0)));
    }

    private static Reply Cancel(TechJob job)
    {
        if (job.CancelRequested)
            return new(new CancelScanResult(false));
        job.Cancellation = job.Stop.CancelAsync();
        return new(new CancelScanResult(true));
    }

    private Reply Start(Attempt a, StartScanArgs start)
    {
        var mode = start.Mode == ScanMode.Development ? CleanMode.AiDev : CleanMode.General;
        var indices = new int[start.RootIds.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            if (!a.RootIndex.TryGetValue(start.RootIds[i], out indices[i]) || !a.Roots[indices[i]].Modes.Contains(mode))
                return Fail(ErrorCode.INVALID_ARGUMENT);
        }

        var stop = CancellationTokenSource.CreateLinkedTokenSource(a.Token);
        Task<AgentScan> task;
        var job = new TechJob(NewId(), clock.GetTimestamp(), stop);
        try { task = scanner.ScanAsync(a.Scope!, mode, indices, GetSettings(), AgentLimits, job, stop.Token); }
        catch (Exception)
        {
            stop.Dispose();
            return Fail(ErrorCode.APP_UNAVAILABLE, stop: true);
        }

        // WindowsScanner rejects immediately if a manual or abandoned native read retains the slot.
        if (task.IsCompletedSuccessfully && task.Result.Status == ScanScopeStatus.Busy)
        {
            stop.Dispose();
            return Fail(ErrorCode.LIMIT_EXCEEDED);
        }
        if (task.IsCompletedSuccessfully && task.Result.Status is ScanScopeStatus.Stale or ScanScopeStatus.Refused)
        {
            stop.Dispose();
            return Fail(ErrorCode.STALE_SCAN, stop: true);
        }

        ForgetResult(a, AccessEvent.ProposalStale);
        a.Job = job;
        Record(AccessEvent.ScanStarted);
        _ = FinishScanAsync(a, job, task);
        return new(new StartScanResult(job.Id));
    }

    private async Task FinishScanAsync(Attempt a, TechJob job, Task<AgentScan> task)
    {
        // Use the scanner's own bounded caller wait/owned-slot semantics. The service never waits for
        // this job from Dispose; the one scanner still owns a native read until it actually unwinds.
        AgentScan? data = null;
        try { data = await task.ConfigureAwait(false); }
        catch (Exception) { }
        var returnedAt = clock.GetTimestamp();
        try
        {
            if (checkPreferences is not null)
            {
                var freshness = await OnLive<Task<bool>?>(a, null, () => checkPreferences(a.Token), a.Token)
                    .ConfigureAwait(false);
                if (freshness is null || !await freshness.ConfigureAwait(false))
                    return;
            }
            await OnLive(a, false, () =>
            {
                if (!ReferenceEquals(a.Job, job))
                    return false;
                a.Job = null;
                if (data?.Status is ScanScopeStatus.Stale or ScanScopeStatus.Refused)
                {
                    Retire(a, AccessEvent.ProtectionChanged);
                    return false;
                }

                var elapsed = clock.GetElapsedTime(job.Started, returnedAt) >= Limits.ScanTime;
                var state = job.CancelRequested ? ScanState.Cancelled : elapsed ? ScanState.Partial : data?.Status switch
                {
                    ScanScopeStatus.Success => data.State,
                    ScanScopeStatus.Cancelled => ScanState.Cancelled,
                    ScanScopeStatus.TimeBudgetExceeded => ScanState.Partial,
                    _ => ScanState.Failed
                };
                var visited = 0;
                var omitted = 0;
                ImmutableArray<Observation> items = [];
                IDisposable? evidenceBinding = null;
                if (!elapsed && !job.CancelRequested && data is { Status: ScanScopeStatus.Success } &&
                    state is ScanState.Complete or ScanState.Partial)
                {
                    visited = Math.Clamp(data.Visited, 0, Limits.VisitedEntries);
                    var itemLimit = Math.Min(visited, Limits.Candidates);
                    if (data.Items.Length > itemLimit || data.Visited != visited)
                        state = ScanState.Partial;
                    var evidence = state == ScanState.Complete ? MatchHistoricalEvidence(a.Scope, data) : null;
                    if (evidence is not null)
                        evidenceBinding = a.Scope;
                    items = [.. data.Items.Take(itemLimit).Select(i => new Observation(
                        new(NewId(), Math.Max(0, i.EstimatedBytes), i.Risk, i.Rule, i.Reason, false), i,
                        evidence?.GetValueOrDefault(i)))];
                    omitted = Math.Clamp(data.Omitted, 0, visited - items.Length);
                }
                if (clock.GetElapsedTime(returnedAt) < Limits.ResultLifetime)
                    a.Result = new(job.Id, returnedAt, state, visited, omitted, items, evidenceBinding);
                Record(state switch
                {
                    ScanState.Complete => AccessEvent.ScanComplete,
                    ScanState.Partial => AccessEvent.ScanPartial,
                    ScanState.Cancelled => AccessEvent.ScanCancelled,
                    _ => AccessEvent.ScanFailed
                });
                return true;
            }, a.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            // CancelAsync marks the source cancelled synchronously, but callbacks may still be draining.
            if (job.Cancellation is { } callbacks)
                await callbacks.ConfigureAwait(false);
            job.Stop.Dispose();
        }
    }

    private static Dictionary<AgentItem, AgentCandidateProvenance>? MatchHistoricalEvidence(IDisposable? binding, AgentScan scan)
    {
        if (binding is null || scan.Provenance is not { } proof || !ReferenceEquals(binding, proof.Binding)
            || proof.Rows.IsDefaultOrEmpty || proof.Rows.Length != scan.Items.Length)
            return null;

        var remaining = new HashSet<AgentItem>(scan.Items, ReferenceEqualityComparer.Instance);
        var originals = new HashSet<CleanItem>(ReferenceEqualityComparer.Instance);
        var matched = new Dictionary<AgentItem, AgentCandidateProvenance>(ReferenceEqualityComparer.Instance);
        foreach (var row in proof.Rows)
        {
            if (row is not { RootKey: not null, Original: not null } || !remaining.Remove(row.Row)
                || !originals.Add(row.Original))
                return null;
            matched.Add(row.Row, row);
        }
        return remaining.Count == 0 ? matched : null;
    }

    // Local historical observation only. A future action must independently validate current scope and identity.
    internal AgentCandidateProvenance? ReadHistoricalCandidate(OpaqueId scanId, OpaqueId candidateId)
    {
        dispatcher.VerifyAccess();
        return active is { } a ? CommitLive<AgentCandidateProvenance?>(a, null, () =>
            CurrentHistoricalResult(a) is { } result && result.Summary.ScanId == scanId
                ? result.ById.GetValueOrDefault(candidateId)?.Provenance : null) : null;
    }

    private Retained? CurrentHistoricalResult(Attempt a) =>
        a.Phase == AccessPhase.Connected && a.Job is null && a.Scope is not null
        && a.Result is { Summary.State: ScanState.Complete } result && ReferenceEquals(a.Scope, result.EvidenceBinding)
        && clock.GetElapsedTime(result.Completed) < Limits.ResultLifetime ? result : null;

    private static Reply Page(Retained result, OpaqueId? cursor)
    {
        var offset = 0;
        if (cursor is { } key && !result.Cursors.TryGetValue(key, out offset))
            return Fail(ErrorCode.INVALID_ARGUMENT);
        var page = result.Items.Skip(offset).Take(Limits.PageSize).Select(i => i.Public).ToArray();
        var next = offset + page.Length;
        OpaqueId? nextCursor = null;
        if (next < result.Items.Length)
        {
            if (!result.CursorForOffset.TryGetValue(next, out var existing))
            {
                existing = NewId();
                result.CursorForOffset.Add(next, existing);
                result.Cursors.Add(existing, next);
            }
            nextCursor = existing;
        }
        return new(new ListCandidatesResult(page, nextCursor));
    }

    private Reply Propose(Attempt a, Retained result, PrepareCleanupArgs prepare)
    {
        if (result.Summary.State != ScanState.Complete)
            return Fail(ErrorCode.STALE_SCAN);
        if (a.Proposal is not null)
            return Fail(ErrorCode.LIMIT_EXCEEDED);

        var items = ImmutableArray.CreateBuilder<AgentItem>(prepare.CandidateIds.Length);
        foreach (var id in prepare.CandidateIds)
        {
            if (result.Submitted.Contains(id) || !result.ById.TryGetValue(id, out var found) ||
                found.Public.Reason == CandidateReason.InspectionOnly ||
                found.Public.Risk is CandidateRisk.Unverified or CandidateRisk.High)
                return Fail(ErrorCode.INVALID_ARGUMENT);
            items.Add(found.Local);
        }

        var lifetime = new[] { Limits.ProposalLifetime, RemainingTime(result.Completed, Limits.ResultLifetime),
            RemainingTime(a.Started, WindowsScanner.ScopeLifetime) }.Min();
        if (lifetime <= TimeSpan.Zero)
            return Fail(ErrorCode.STALE_SCAN);
        result.Submitted.UnionWith(prepare.CandidateIds);
        var p = new LocalProposal(NewId(), clock.GetTimestamp(), lifetime, items.MoveToImmutable());
        a.Proposal = p;
        LastProposalEvent = AccessEvent.ProposalPending;
        Record(LastProposalEvent);
        // v1 validates the UTC projection independently; the actual expiry uses monotonic elapsed time.
        return new(new PrepareCleanupResult(p.Id, p.Items.Length, p.Items.Length, DateTimeOffset.UtcNow + lifetime));
    }

    internal async Task<bool> OpenReviewAsync(OpaqueId id)
    {
        dispatcher.VerifyAccess();
        if (active is not { } a)
            return false;
        var (proposal, generation, validation) =
            CommitLive<(LocalProposal?, int, Task<ScanScopeStatus>?)>(a, default, () =>
            {
                if (a.Phase != AccessPhase.Connected)
                    return default;
                ExpireObservations(a);
                if (a.Proposal is not { } found || found.Id != id)
                    return default;
                a.Review = null;
                var reviewGeneration = ++a.ReviewGeneration;
                Notify();
                return (found, reviewGeneration, BeginValidation(a, a.Token));
            });
        if (proposal is null || validation is null)
            return false;

        ScanScopeStatus status;
        try { status = await validation.WaitAsync(a.Token); }
        catch (Exception) { status = ScanScopeStatus.Stale; }
        var endpoint = CommitLive<IAgentEndpoint?>(a, null, () =>
        {
            ExpireObservations(a);
            if (!ReferenceEquals(a.Proposal, proposal) || a.ReviewGeneration != generation)
                return null;
            if (status == ScanScopeStatus.Success)
                return a.Endpoint;
            if (status is not (ScanScopeStatus.Busy or ScanScopeStatus.TimeBudgetExceeded))
                Retire(a, AccessEvent.ProtectionChanged);
            return null;
        });
        if (endpoint is null)
            return false;

        bool channelCurrent;
        try { channelCurrent = await Task.Run(endpoint.IsQuiet, a.Token); }
        catch (Exception) { channelCurrent = false; }
        if (!channelCurrent)
            return false;
        return CommitLive(a, false, () =>
        {
            ExpireObservations(a);
            if (!ReferenceEquals(a.Proposal, proposal) || a.ReviewGeneration != generation)
                return false;
            a.Review = new(proposal.Id, proposal.Items);
            Notify();
            return true;
        });
    }

    internal void CloseReview()
    {
        dispatcher.VerifyAccess();
        if (active is { } a)
        {
            a.ReviewGeneration++;
            a.Review = null;
        }
        Notify();
    }

    internal bool Discard(OpaqueId id)
    {
        dispatcher.VerifyAccess();
        if (active is not { } a)
            return false;
        return CommitLive(a, false, () =>
        {
            if (a.Phase != AccessPhase.Connected)
                return false;
            ExpireObservations(a);
            if (a.Proposal?.Id != id)
                return false;
            EndProposal(a, AccessEvent.ProposalDiscarded);
            Notify();
            return true;
        });
    }

    private void ExpireObservations(Attempt a)
    {
        if (a.Result is { } result && RemainingTime(result.Completed, Limits.ResultLifetime) == TimeSpan.Zero)
            ForgetResult(a, AccessEvent.ProposalExpired);
        if (a.Proposal is { } p && RemainingTime(p.Started, p.Lifetime) == TimeSpan.Zero)
            EndProposal(a, AccessEvent.ProposalExpired);
    }

    private void ForgetResult(Attempt a, AccessEvent reason)
    {
        a.DetachedCleanup?.ForgetResult();
        a.Result = null;
        if (a.Proposal is not null)
            EndProposal(a, reason);
    }

    private void EndProposal(Attempt a, AccessEvent reason)
    {
        a.Proposal = null;
        a.Review = null;
        LastProposalEvent = reason;
        Record(reason);
    }
}

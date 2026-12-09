using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal enum AccessPhase { Off, Binding, Waiting, Decision, Verifying, Connected }
internal enum AccessEvent
{
    None, BindingRefused, EndpointUnavailable, Pairing, Denied, Expired, PeerRefused, Connected, Disconnected,
    Revoked, ProtectionChanged, Closed, ProtocolStopped, RateLimited, ScanStarted, ScanComplete, ScanPartial,
    ScanCancelled, ScanFailed, ProposalPending, ProposalDiscarded, ProposalExpired, ProposalStale, ProposalRevoked
}

internal sealed record AgentPrompt(AgentPeer Peer);
internal sealed record AgentProposalNotice(OpaqueId Id, int Count);
internal sealed record AgentReview(OpaqueId Id, ImmutableArray<AgentItem> Items);
internal readonly record struct AgentAuditEntry(DateTimeOffset Utc, AccessEvent Event);

/// <summary>One dispatcher owns the grant, permission transitions, scan and proposal publication.</summary>
internal sealed partial class AgentAccessService(Dispatcher dispatcher, IAgentScopeScanner scanner,
    Func<ScanSettings> currentSettings, Func<IAgentEndpoint> openEndpoint, TimeProvider clock,
    Func<CancellationToken, Task<bool>>? checkPreferences = null) : IDisposable
{
    private Attempt? active;
    private bool closed;
    private bool preferencesAvailable = checkPreferences is null;
    private readonly Queue<AgentAuditEntry> audit = new(128);
    internal event Action? Changed;
    internal AccessEvent LastEvent { get; private set; }
    internal AccessEvent LastProposalEvent { get; private set; }
    private Attempt? Visible => active is { } a && a.Lifetime.Terminal is null ? a : null;
    internal AccessPhase Phase => Visible?.Phase ?? AccessPhase.Off;
    internal bool IsEnabled => Phase >= AccessPhase.Waiting;
    internal AgentPrompt? Prompt => Visible is { Phase: AccessPhase.Decision } a ? a.Prompt : null;
    internal AgentProposalNotice? Pending => Visible?.Proposal is { } p ? new(p.Id, p.Items.Length) : null;
    internal AgentReview? Review => Visible?.Review;
    internal ImmutableArray<string> ScopeLabels => Visible is { Phase: >= AccessPhase.Waiting } a
        ? [.. a.Roots.Select(r => $"{r.Public.Label} ({ModesText(r.Modes)})")] : [];
    internal TimeSpan Remaining => Visible switch
    {
        { Phase: AccessPhase.Connected } a => RemainingTime(a.Started, WindowsScanner.ScopeLifetime),
        { Phase: >= AccessPhase.Waiting } a => RemainingTime(a.Opened, Limits.PairingTime),
        _ => TimeSpan.Zero
    };

    internal AgentAuditEntry[] AuditSnapshot()
    {
        dispatcher.VerifyAccess();
        return [.. audit];
    }

    internal bool PreferencesAvailable => preferencesAvailable;

    internal void SetPreferencesAvailable(bool available)
    {
        dispatcher.VerifyAccess();
        if (closed)
            return;
        preferencesAvailable = available;
        if (!available && active is { } a)
            Retire(a, AccessEvent.ProtectionChanged);
        else
            Notify();
    }

    internal static AgentAccessService Create(Dispatcher dispatcher, WindowsScanner scanner, Func<ScanSettings> settings,
        Func<CancellationToken, Task<bool>>? checkPreferences = null) =>
        new(dispatcher, new AgentScopeScanner(scanner), settings, WindowsAgentEndpoint.Open, TimeProvider.System,
            checkPreferences);

    internal async Task<bool> EnableAsync(IReadOnlyList<AgentRootSelection> selections)
    {
        dispatcher.VerifyAccess();
        if (closed || !preferencesAvailable || active is not null)
            return false;
        if (selections.Count is < 1 or > Limits.SharedRoots)
        {
            Record(AccessEvent.BindingRefused);
            return false;
        }

        var choices = selections.ToArray();
        if (choices.Any(s => string.IsNullOrWhiteSpace(s.Path) || !ContractValidation.IsLabel(s.Alias) ||
                s.Modes.IsDefaultOrEmpty || s.Modes.Length > 2 || s.Modes.Any(m => !Enum.IsDefined(m)) ||
                s.Modes.Distinct().Count() != s.Modes.Length) ||
            choices.Select(s => s.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length ||
            choices.Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length)
        {
            Record(AccessEvent.BindingRefused);
            return false;
        }

        var attempt = new Attempt(clock.GetTimestamp(),
            [.. choices.Select(c => new GrantedRoot(new(NewId(), c.Alias), c.Modes))]);
        active = attempt;
        LastProposalEvent = AccessEvent.None;
        Notify();
        AgentBinding? binding = null;
        var transferred = false;
        try
        {
            if (checkPreferences is not null)
            {
                var ready = await checkPreferences(attempt.Token);
                if (!ReferenceEquals(active, attempt))
                    return false;
                if (!ready || !IsLive(attempt))
                {
                    Retire(attempt, AccessEvent.BindingRefused);
                    return false;
                }
            }
            var settings = GetSettings();
            binding = await scanner.BindAsync([.. choices.Select(c => new ScanScopeSelection(c.Path, c.Modes))],
                settings, attempt.Token).ConfigureAwait(false);
            if (checkPreferences is not null && binding.Status == ScanScopeStatus.Success)
            {
                var freshness = await OnLive<Task<bool>?>(attempt, null, () => checkPreferences(attempt.Token),
                    attempt.Token).ConfigureAwait(false);
                if (freshness is null || !await freshness.ConfigureAwait(false))
                {
                    await OnOwner(() => { Retire(attempt, AccessEvent.ProtectionChanged); return false; },
                        CancellationToken.None).ConfigureAwait(false);
                    return false;
                }
            }
            return await OnLive(attempt, false, () =>
            {
                if (binding is not { Status: ScanScopeStatus.Success, Scope: { } scope })
                {
                    Retire(attempt, AccessEvent.BindingRefused);
                    return false;
                }

                attempt.Scope = scope;
                transferred = true;
                try
                {
                    StartEndpoint(attempt);
                    return IsLive(attempt);
                }
                catch (Exception)
                {
                    Retire(attempt, AccessEvent.EndpointUnavailable);
                    return false;
                }
            }, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested || dispatcher.HasShutdownStarted)
        {
            return false;
        }
        catch (Exception)
        {
            try
            {
                await OnOwner(() =>
                {
                    Retire(attempt, AccessEvent.BindingRefused);
                    return true;
                }, attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            return false;
        }
        finally
        {
            // A successful binding remains owned by this continuation until the dispatcher accepts
            // it. Shutdown can abandon a queued dispatcher operation but cannot abandon this cleanup.
            if (!transferred)
                binding?.Scope?.Dispose();
        }
    }

    private void StartEndpoint(Attempt attempt)
    {
        var endpoint = attempt.Endpoint = openEndpoint();
        attempt.Opened = clock.GetTimestamp();
        attempt.Phase = AccessPhase.Waiting;
        attempt.Timer = clock.CreateTimer(_ => QueueTick(attempt), null, TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));
        Record(AccessEvent.Pairing);
        _ = Task.Run(() => ServeAsync(attempt, endpoint));
    }

    internal bool Decide(AgentPrompt prompt, bool accept)
    {
        dispatcher.VerifyAccess();
        if (active is not { } a)
            return false;
        return CommitLive(a, false, () =>
        {
            if (a.Phase != AccessPhase.Decision || !ReferenceEquals(a.Prompt, prompt))
                return false;
            a.Prompt = null;
            a.Phase = AccessPhase.Verifying;
            a.Decision.TrySetResult(accept);
            Notify();
            return true;
        });
    }

    internal void Revoke()
    {
        dispatcher.VerifyAccess();
        if (active is { } a)
            Retire(a, AccessEvent.Revoked);
    }

    internal void InvalidateProtections()
    {
        dispatcher.VerifyAccess();
        if (active is { } a)
            Retire(a, AccessEvent.ProtectionChanged);
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (closed)
            return;
        closed = true;
        if (active is { } a)
            Retire(a, AccessEvent.Closed);
        audit.Clear();
    }

    private void QueueTick(Attempt a)
    {
        if (a.Token.IsCancellationRequested || Interlocked.Exchange(ref a.TickQueued, 1) != 0)
            return;
        _ = dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref a.TickQueued, 0);
            CommitLive(a, false, () =>
            {
                ExpireObservations(a);
                Notify();
                return true;
            });
        }, DispatcherPriority.Background, a.Token);
    }

    private bool IsLive(Attempt a)
    {
        dispatcher.VerifyAccess();
        if (closed || !ReferenceEquals(active, a) || a.Token.IsCancellationRequested || a.Lifetime.Terminal is not null)
            return false;
        if (clock.GetElapsedTime(a.Started) >= WindowsScanner.ScopeLifetime ||
            (a.Phase is >= AccessPhase.Waiting and < AccessPhase.Connected &&
                clock.GetElapsedTime(a.Opened) >= Limits.PairingTime))
        {
            Retire(a, AccessEvent.Expired);
            return false;
        }
        return true;
    }

    private T CommitLive<T>(Attempt a, T inactive, Func<T> action) =>
        a.Lifetime.Commit(inactive, () => IsLive(a) ? action() : inactive);

    internal void Present(Action render)
    {
        dispatcher.VerifyAccess();
        if (active is { } a)
            a.Lifetime.Present(render);
        else
            render();
    }

    private void Retire(Attempt a, AccessEvent reason)
    {
        dispatcher.VerifyAccess();
        if (!ReferenceEquals(active, a))
            return;

        // The owner detaches only this attempt; a transport may already have set its terminal reason.
        a.Lifetime.TryTerminate(reason);
        reason = a.Lifetime.Terminal!.Value;
        active = null;
        a.Prompt = null;
        if (a.Proposal is not null)
            LastProposalEvent = reason switch
            {
                AccessEvent.Expired => AccessEvent.ProposalExpired,
                AccessEvent.Revoked or AccessEvent.Closed or AccessEvent.Disconnected => AccessEvent.ProposalRevoked,
                _ => AccessEvent.ProposalStale
            };
        a.Proposal = null;
        a.Review = null;
        a.Job = null;
        a.Result = null;
        ForgetDetachedGrants(a);
        var endpoint = a.Endpoint;
        var scope = a.Scope;
        a.Endpoint = null;
        a.Scope = null;
        a.Requests.Clear();
        a.RootIndex.Clear();
        a.Roots = [];
        a.Timer?.Dispose();
        _ = CancelAndDisposeAsync(a.Stop);
        scope?.Dispose();
        endpoint?.Dispose();
        Record(reason);
    }

    private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        finally { source.Dispose(); }
    }

    private ScanSettings GetSettings() => currentSettings() ?? throw new InvalidOperationException();
    private void Notify() => Changed?.Invoke();
    private void Record(AccessEvent kind, bool notify = true)
    {
        LastEvent = kind;
        if (audit.Count == 128)
            audit.Dequeue();
        audit.Enqueue(new(clock.GetUtcNow(), kind));
        if (notify)
            Notify();
    }

    private TimeSpan RemainingTime(long since, TimeSpan budget) =>
        TimeSpan.FromTicks(Math.Max(0, (budget - clock.GetElapsedTime(since)).Ticks));
    private static OpaqueId NewId() => new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(Limits.IdLength / 2)));
    private static string ModesText(ImmutableArray<CleanMode> modes) => modes.Length == 2 ? "IA y desarrollo; limpieza general"
        : modes[0] == CleanMode.AiDev ? "IA y desarrollo" : "Limpieza general";

    private sealed record GrantedRoot(Root Public, ImmutableArray<CleanMode> Modes);
    private sealed class Attempt
    {
        internal readonly CancellationTokenSource Stop = new();
        internal CancellationToken Token { get; }
        internal readonly long Started;
        internal ImmutableArray<GrantedRoot> Roots;
        internal readonly Dictionary<OpaqueId, int> RootIndex;
        internal TechJob? Job;
        internal Retained? Result;
        internal DetachedCleanup? DetachedCleanup;
        internal LocalProposal? Proposal;
        internal AgentReview? Review;
        internal int ReviewGeneration;
        internal readonly AgentAttemptLifetime Lifetime = new();
        internal readonly Queue<long> Requests = new(Limits.RequestsPerWindow);
        internal long Opened;
        internal int TickQueued;
        internal AccessPhase Phase = AccessPhase.Binding;
        internal IDisposable? Scope;
        internal ITimer? Timer;
        internal IAgentEndpoint? Endpoint;
        internal AgentPrompt? Prompt;
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Attempt(long started, ImmutableArray<GrantedRoot> roots)
        {
            (Started, Roots, Token) = (started, roots, Stop.Token);
            RootIndex = roots.Select((r, i) => (r.Public.Id, i)).ToDictionary(pair => pair.Id, pair => pair.i);
        }
    }
}

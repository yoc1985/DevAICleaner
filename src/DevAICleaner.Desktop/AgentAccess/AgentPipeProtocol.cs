using System.IO;
using System.Security.Cryptography;
using System.Windows.Threading;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed partial class AgentAccessService
{
    private async Task ServeAsync(Attempt a, IAgentEndpoint endpoint)
    {
        var terminal = AccessEvent.Disconnected;
        var paired = false;
        IAgentPeer? peer = null;
        try
        {
            using var timeout = new CancellationTokenSource(RemainingTime(a.Opened, Limits.PairingTime), clock);
            using var pairing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, a.Token);
            var token = pairing.Token;
            await endpoint.ConnectAsync(token).ConfigureAwait(false);
            // Hold the original Windows process object before consuming data supplied by the peer.
            peer = endpoint.Identify();
            await PipeWire.ReadSignalAsync(endpoint.Channel, FrameKind.Hello, token).ConfigureAwait(false);
            if (peer is null || !peer.IsCurrent() || !endpoint.IsQuiet())
            {
                terminal = AccessEvent.PeerRefused;
                await PipeWire.WriteRejectionAsync(endpoint.Channel, ErrorCode.ACCESS_DENIED, token).ConfigureAwait(false);
                return;
            }

            var decision = await OnLive<Task<bool>?>(a, null, () =>
            {
                if (a.Phase != AccessPhase.Waiting || token.IsCancellationRequested)
                    return null;
                a.Prompt = new(peer.Display);
                a.Phase = AccessPhase.Decision;
                Notify();
                return a.Decision.Task;
            }, token).ConfigureAwait(false);
            if (decision is null)
                return;

            while (!decision.IsCompleted)
            {
                await Task.WhenAny(decision, Task.Delay(TimeSpan.FromMilliseconds(150), clock, token))
                    .WaitAsync(token).ConfigureAwait(false);
                // While the prompt is open, EOF or premature data retires this exact attempt.
                if (!endpoint.IsQuiet() || !peer.IsCurrent())
                    return;
            }

            if (!await decision.ConfigureAwait(false))
            {
                terminal = AccessEvent.Denied;
                await PipeWire.WriteRejectionAsync(endpoint.Channel, ErrorCode.ACCESS_DENIED, token).ConfigureAwait(false);
                return;
            }

            if (!endpoint.IsQuiet() || !peer.IsCurrent())
            {
                terminal = AccessEvent.PeerRefused;
                return;
            }
            terminal = AccessEvent.ProtectionChanged;
            var validation = await OnLive(a, Task.FromResult(ScanScopeStatus.Cancelled),
                () => BeginValidation(a, token), token).ConfigureAwait(false);
            if (await validation.WaitAsync(token).ConfigureAwait(false) != ScanScopeStatus.Success)
                return;

            if (!endpoint.IsQuiet() || !peer.IsCurrent())
            {
                terminal = AccessEvent.PeerRefused;
                return;
            }
            terminal = AccessEvent.ProtocolStopped;
            var challengeStart = clock.GetTimestamp();
            using var challengeTimer = new CancellationTokenSource(Limits.ChallengeTime, clock);
            using var challenge = CancellationTokenSource.CreateLinkedTokenSource(token, challengeTimer.Token);
            var proofToken = challenge.Token;
            if (!await WriteOnOwner(a, AccessPhase.Verifying, proofToken,
                    () => clock.GetElapsedTime(challengeStart) < Limits.ChallengeTime
                        ? PipeWire.WriteSignalAsync(endpoint.Channel, FrameKind.Accepted, proofToken)
                        : null).ConfigureAwait(false))
                return;

            var proof = await OnLive<Task<bool>?>(a, null, () =>
                    proofToken.IsCancellationRequested || clock.GetElapsedTime(challengeStart) >= Limits.ChallengeTime
                        ? null : VerifyProofAsync(endpoint.Channel, proofToken), proofToken)
                .ConfigureAwait(false);
            if (proof is null || !await proof.ConfigureAwait(false) ||
                !endpoint.IsQuiet() || !peer.IsCurrent())
                return;

            // The one proof is consumed by this transition. No request is read until Ready is written.
            if (!await WriteOnOwner(a, AccessPhase.Verifying, proofToken, () =>
                    clock.GetElapsedTime(challengeStart) < Limits.ChallengeTime
                        ? PipeWire.WriteSignalAsync(endpoint.Channel, FrameKind.Ready, proofToken)
                        : null).ConfigureAwait(false))
                return;

            paired = await OnLive(a, false, () =>
                {
                    if (a.Phase != AccessPhase.Verifying || proofToken.IsCancellationRequested ||
                        clock.GetElapsedTime(challengeStart) >= Limits.ChallengeTime)
                        return false;
                    a.Phase = AccessPhase.Connected;
                    Record(AccessEvent.Connected);
                    return true;
                }, proofToken).ConfigureAwait(false);
            if (!paired)
                return;

            for (var seq = 1; seq < int.MaxValue; seq++)
            {
                terminal = AccessEvent.ProtocolStopped;
                // An idle client may keep its grant, but an incomplete frame gets only the exchange
                // budget from its first byte. PipeWire still owns framing and strict typed decoding.
                using var input = new RequestReadWindow(endpoint.Channel, clock);
                var request = await PipeWire.ReadRequestAsync(input, seq, a.Token).ConfigureAwait(false);
                if (input.Expired)
                    return;
                if (!peer.IsCurrent())
                {
                    terminal = AccessEvent.PeerRefused;
                    return;
                }
                if (!endpoint.IsQuiet())
                    return;

                var exchangeStart = clock.GetTimestamp();
                using var exchangeTimer = new CancellationTokenSource(Limits.ExchangeTime, clock);
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(a.Token, exchangeTimer.Token);
                var exchangeToken = exchange.Token;
                var denied = new Admission(ErrorCode.ACCESS_DENIED);
                var admission = await OnLive(a, denied, () => clock.GetElapsedTime(exchangeStart) < Limits.ExchangeTime
                        ? Admit(a, request.Arguments, exchangeToken)
                        : denied, exchangeToken)
                    .ConfigureAwait(false);
                var status = admission.Validation is { } check
                    ? await check.WaitAsync(exchangeToken).ConfigureAwait(false)
                    : ScanScopeStatus.Success;
                if (!peer.IsCurrent())
                {
                    terminal = AccessEvent.PeerRefused;
                    return;
                }
                if (!endpoint.IsQuiet())
                    return;
                var send = await OnLive<(Task? Reply, bool Stop)>(a, (null, true), () =>
                {
                    if (a.Phase != AccessPhase.Connected || exchangeToken.IsCancellationRequested ||
                        clock.GetElapsedTime(exchangeStart) >= Limits.ExchangeTime)
                        return (Reply: (Task?)null, Stop: true);
                    var reply = ReplyFor(a, request.Arguments, admission, status);
                    if (!IsLive(a) || exchangeToken.IsCancellationRequested ||
                        clock.GetElapsedTime(exchangeStart) >= Limits.ExchangeTime)
                        return (Reply: (Task?)null, Stop: true);
                    if (reply.Stop)
                    {
                        ForgetResult(a, AccessEvent.ProposalStale);
                        a.Review = null;
                        if (!IsLive(a))
                            return (Reply: (Task?)null, Stop: true);
                    }
                    if (reply.Error is null && reply.Result is PrepareCleanupResult proposal &&
                        (a.Proposal is not { } current || current.Id != proposal.ProposalId ||
                            RemainingTime(current.Started, current.Lifetime) == TimeSpan.Zero))
                        reply = Fail(ErrorCode.STALE_SCAN);
                    var writing = reply.Error is { } code
                        ? PipeWire.WriteErrorAsync(endpoint.Channel, request, code, exchangeToken)
                        : PipeWire.WriteSuccessAsync(endpoint.Channel, request, reply.Result!, exchangeToken);
                    if (reply.Stop)
                        a.Lifetime.TryTerminate(admission.RateLimited ? AccessEvent.RateLimited :
                            AccessEvent.ProtectionChanged);
                    return (Reply: (Task?)writing, Stop: reply.Stop);
                }, exchangeToken).ConfigureAwait(false);
                if (send.Reply is null)
                    return;
                await send.Reply.ConfigureAwait(false);
                if (send.Stop)
                {
                    terminal = admission.RateLimited ? AccessEvent.RateLimited : AccessEvent.ProtectionChanged;
                    return;
                }
            }
        }
        catch (EndOfStreamException) { terminal = AccessEvent.Disconnected; }
        catch (IOException) { terminal = AccessEvent.Disconnected; }
        catch (OperationCanceledException) { }
        catch (Exception) { terminal = AccessEvent.ProtocolStopped; }
        finally
        {
            if (!paired && clock.GetElapsedTime(a.Opened) >= Limits.PairingTime)
                terminal = AccessEvent.Expired;
            // Invalidate before posting cleanup or disposing the peer. The owner's commit uses
            // the same gate; merely posting (even at a higher dispatcher priority) is not enough.
            a.Lifetime.TryTerminate(terminal);
            try
            {
                Task<bool> cleanup;
                try
                {
                    cleanup = OnOwner(() =>
                    {
                        Retire(a, terminal); // deliberately not OnLive; it compares the attempt by reference
                        return true;
                    }, a.Token);
                }
                finally { peer?.Dispose(); }
                await cleanup.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    private Task<T> OnOwner<T>(Func<T> callback, CancellationToken token) =>
        dispatcher.InvokeAsync(callback, DispatcherPriority.Background, token).Task;

    private Task<T> OnLive<T>(Attempt a, T inactive, Func<T> commit, CancellationToken token) =>
        OnOwner(() => CommitLive(a, inactive, commit), token);

    private static async Task<bool> VerifyProofAsync(Stream channel, CancellationToken token)
    {
        var nonce = RandomNumberGenerator.GetBytes(Limits.NonceLength / 2);
        try
        {
            await PipeWire.WriteProofAsync(channel, FrameKind.Challenge, Convert.ToHexStringLower(nonce), token)
                .ConfigureAwait(false);
            var response = Convert.FromHexString(
                await PipeWire.ReadProofAsync(channel, FrameKind.ChallengeResponse, token).ConfigureAwait(false));
            try { return CryptographicOperations.FixedTimeEquals(nonce, response); }
            finally { CryptographicOperations.ZeroMemory(response); }
        }
        finally { CryptographicOperations.ZeroMemory(nonce); }
    }

    private async Task<bool> WriteOnOwner(Attempt a, AccessPhase phase, CancellationToken token, Func<Task?> write)
    {
        var sending = await OnLive<Task?>(a, null, () => a.Phase == phase && !token.IsCancellationRequested ? write() : null,
            token).ConfigureAwait(false);
        if (sending is null)
            return false;
        await sending.ConfigureAwait(false);
        return true;
    }

    private Task<ScanScopeStatus> BeginValidation(Attempt a, CancellationToken token)
    {
        if (!IsLive(a) || a.Scope is null || token.IsCancellationRequested)
            return Task.FromResult(ScanScopeStatus.Cancelled);
        return checkPreferences is null ? Validate() : ValidateWithPreferencesAsync();

        Task<ScanScopeStatus> Validate()
        {
            if (a.Scope is not { } scope || token.IsCancellationRequested)
                return Task.FromResult(ScanScopeStatus.Cancelled);
            try { return scanner.ValidateAsync(scope, GetSettings(), token); }
            catch (Exception) { return Task.FromResult(ScanScopeStatus.Stale); }
        }

        async Task<ScanScopeStatus> ValidateWithPreferencesAsync()
        {
            if (!await checkPreferences(token))
                return ScanScopeStatus.Stale;
            var validation = await OnLive<Task<ScanScopeStatus>?>(a, null, Validate, token);
            return validation is null ? ScanScopeStatus.Cancelled : await validation;
        }
    }

    private sealed class RequestReadWindow(Stream pipe, TimeProvider clock) : Stream
    {
        private CancellationTokenSource? timeout;
        private long began;
        internal bool Expired => timeout is not null && clock.GetElapsedTime(began) >= Limits.ExchangeTime;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (timeout is null)
            {
                var read = await pipe.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read > 0)
                {
                    began = clock.GetTimestamp();
                    timeout = new(Limits.ExchangeTime, clock);
                }
                return read;
            }
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            return await pipe.ReadAsync(buffer, window.Token).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                timeout?.Dispose();
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

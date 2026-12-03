using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.Mcp;

internal sealed class NamedPipeGateway : IAppGateway, IAsyncDisposable
{
    private readonly string pipeName;
    private readonly TimeSpan pairingTime;
    private readonly TimeSpan challengeTime;
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private NamedPipeClientStream? pipe;
    private ErrorCode? terminal;
    private int sequence;
    private int disposed;

    public NamedPipeGateway() : this(Limits.PipeName, Limits.PairingTime, Limits.ChallengeTime) { }

    // Test assembly only. Production composition never receives an endpoint or timeout from the caller.
    internal NamedPipeGateway(string pipeName, TimeSpan pairingTime, TimeSpan challengeTime) =>
        (this.pipeName, this.pairingTime, this.challengeTime) = (pipeName, pairingTime, challengeTime);

    public Task<Outcome<ListRootsResult>> ListRootsAsync(ListRootsArgs args, CancellationToken token) =>
        ExchangeAsync<ListRootsResult>(args, token);
    public Task<Outcome<StartScanResult>> StartScanAsync(StartScanArgs args, CancellationToken token) =>
        ExchangeAsync<StartScanResult>(args, token);
    public Task<Outcome<ScanStatusResult>> ScanStatusAsync(ScanStatusArgs args, CancellationToken token) =>
        ExchangeAsync<ScanStatusResult>(args, token);
    public Task<Outcome<ListCandidatesResult>> ListCandidatesAsync(ListCandidatesArgs args, CancellationToken token) =>
        ExchangeAsync<ListCandidatesResult>(args, token);
    public Task<Outcome<CancelScanResult>> CancelScanAsync(CancelScanArgs args, CancellationToken token) =>
        ExchangeAsync<CancelScanResult>(args, token);
    public Task<Outcome<PrepareCleanupResult>> PrepareCleanupAsync(PrepareCleanupArgs args, CancellationToken token) =>
        ExchangeAsync<PrepareCleanupResult>(args, token);

    private async Task<Outcome<T>> ExchangeAsync<T>(IArguments args, CancellationToken token) where T : class, IResult
    {
        if (ContractValidation.Check(args) is { } invalid)
            return Outcome<T>.Failure(invalid);
        if (!slot.Wait(0))
            return Outcome<T>.Failure(ErrorCode.LIMIT_EXCEEDED);
        var failure = ErrorCode.APP_UNAVAILABLE;
        try
        {
            if (Volatile.Read(ref disposed) != 0)
                return Outcome<T>.Failure(ErrorCode.APP_UNAVAILABLE);
            if (terminal is { } error)
                return Outcome<T>.Failure(error);

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (pipe is null)
            {
                pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(Limits.ConnectTime, lifetime.Token).ConfigureAwait(false);
                failure = ErrorCode.ACCESS_DENIED;
                var rejection = await PairAsync(pipe, lifetime.Token).ConfigureAwait(false);
                if (rejection is { } denied)
                    return Stop<T>(denied);
                failure = ErrorCode.APP_UNAVAILABLE;
            }

            if (sequence == int.MaxValue)
                return Stop<T>(ErrorCode.LIMIT_EXCEEDED);
            using var exchange = Deadline(lifetime.Token, Limits.ExchangeTime);
            await PipeWire.WriteRequestAsync(pipe, ++sequence, args, exchange.Token).ConfigureAwait(false);
            var result = await PipeWire.ReadReplyAsync<T>(pipe, sequence, args, exchange.Token).ConfigureAwait(false);
            return result.Error is ErrorCode.ACCESS_DENIED or ErrorCode.APP_UNAVAILABLE
                ? Stop<T>(result.Error.Value) : result;
        }
        catch (UnauthorizedAccessException)
        {
            return Stop<T>(ErrorCode.ACCESS_DENIED);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException)
        {
            return Stop<T>(failure);
        }
        finally { slot.Release(); }
    }

    private async Task<ErrorCode?> PairAsync(Stream connection, CancellationToken token)
    {
        using var pairing = Deadline(token, pairingTime);
        await PipeWire.WriteSignalAsync(connection, FrameKind.Hello, pairing.Token).ConfigureAwait(false);
        if (await PipeWire.ReadDecisionAsync(connection, pairing.Token).ConfigureAwait(false) is { } denied)
            return denied;

        using var challenge = Deadline(pairing.Token, challengeTime);
        var nonce = await PipeWire.ReadProofAsync(connection, FrameKind.Challenge, challenge.Token).ConfigureAwait(false);
        await PipeWire.WriteProofAsync(connection, FrameKind.ChallengeResponse, nonce, challenge.Token).ConfigureAwait(false);
        await PipeWire.ReadSignalAsync(connection, FrameKind.Ready, challenge.Token).ConfigureAwait(false);
        return null;
    }

    private Outcome<T> Stop<T>(ErrorCode error) where T : class, IResult
    {
        terminal = error;
        ClosePipe();
        return Outcome<T>.Failure(error);
    }

    private void ClosePipe()
    {
        var old = pipe;
        pipe = null;
        old?.Dispose();
    }

    private static CancellationTokenSource Deadline(CancellationToken token, TimeSpan time)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(time);
        return deadline;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        await shutdown.CancelAsync().ConfigureAwait(false);
        await slot.WaitAsync().ConfigureAwait(false);
        try
        {
            ClosePipe();
            shutdown.Dispose();
        }
        finally { slot.Release(); }
    }
}

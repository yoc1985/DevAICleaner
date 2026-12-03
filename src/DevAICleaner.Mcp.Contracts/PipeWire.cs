using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevAICleaner.Mcp.Contracts.V1;

public sealed record PipeRequest(int Sequence, Operation Operation, IArguments Arguments);

/// <summary>One little-endian uint32 size followed by exactly that many UTF-8 bytes. No pipelining.</summary>
public static class PipeWire
{
    private sealed record Frame(int Version, FrameKind Kind, JsonElement Body);
    private sealed record Empty;
    private sealed record Rejection(ErrorCode Code);
    private sealed record Proof(string Nonce);
    private sealed record RequestBody(int Sequence, Operation Operation, JsonElement Arguments);
    private sealed record ReplyBody(int Sequence, Operation Operation,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Result = default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ErrorCode? Error = null);

    public static Task WriteSignalAsync(Stream stream, FrameKind kind, CancellationToken token)
    {
        Require(kind is FrameKind.Hello or FrameKind.Accepted or FrameKind.Ready);
        return WriteAsync(stream, kind, new Empty(), token);
    }

    public static Task WriteRejectionAsync(Stream stream, ErrorCode code, CancellationToken token)
    {
        Require(IsRejection(code));
        return WriteAsync(stream, FrameKind.Rejected, new Rejection(code), token);
    }

    public static async Task<ErrorCode?> ReadDecisionAsync(Stream stream, CancellationToken token)
    {
        var frame = await ReadAsync(stream, token).ConfigureAwait(false);
        if (frame.Kind == FrameKind.Accepted)
        {
            _ = StrictJson.Read<Empty>(frame.Body);
            return null;
        }
        Require(frame.Kind == FrameKind.Rejected);
        var error = StrictJson.Read<Rejection>(frame.Body).Code;
        Require(IsRejection(error));
        return error;
    }

    public static async Task ReadSignalAsync(Stream stream, FrameKind kind, CancellationToken token)
    {
        Require(kind is FrameKind.Hello or FrameKind.Accepted or FrameKind.Ready);
        var frame = await ReadAsync(stream, token).ConfigureAwait(false);
        Require(frame.Kind == kind);
        _ = StrictJson.Read<Empty>(frame.Body);
    }

    public static Task WriteProofAsync(Stream stream, FrameKind kind, string nonce, CancellationToken token)
    {
        Require((kind is FrameKind.Challenge or FrameKind.ChallengeResponse) && ContractValidation.IsNonce(nonce));
        return WriteAsync(stream, kind, new Proof(nonce), token);
    }

    public static async Task<string> ReadProofAsync(Stream stream, FrameKind kind, CancellationToken token)
    {
        Require(kind is FrameKind.Challenge or FrameKind.ChallengeResponse);
        var frame = await ReadAsync(stream, token).ConfigureAwait(false);
        Require(frame.Kind == kind);
        var nonce = StrictJson.Read<Proof>(frame.Body).Nonce;
        Require(ContractValidation.IsNonce(nonce));
        return nonce;
    }

    public static Task WriteRequestAsync(Stream stream, int sequence, IArguments args, CancellationToken token)
    {
        Require(sequence > 0 && ContractValidation.Check(args) is null);
        return WriteAsync(stream, FrameKind.Request,
            new RequestBody(sequence, ContractValidation.OperationOf(args), StrictJson.Element<object>(args)), token);
    }

    public static async Task<PipeRequest> ReadRequestAsync(Stream stream, int expectedSequence, CancellationToken token)
    {
        var frame = await ReadAsync(stream, token).ConfigureAwait(false);
        Require(frame.Kind == FrameKind.Request);
        var body = StrictJson.Read<RequestBody>(frame.Body);
        Require(expectedSequence > 0 && body.Sequence == expectedSequence);
        var args = ReadArguments(body.Operation, body.Arguments);
        Require(ContractValidation.Check(args) is null);
        return new(body.Sequence, body.Operation, args);
    }

    public static IArguments ReadArguments(Operation operation, JsonElement args) => operation switch
    {
        Operation.ListRoots => StrictJson.Read<ListRootsArgs>(args),
        Operation.StartScan => StrictJson.Read<StartScanArgs>(args),
        Operation.ScanStatus => StrictJson.Read<ScanStatusArgs>(args),
        Operation.ListCandidates => StrictJson.Read<ListCandidatesArgs>(args),
        Operation.CancelScan => StrictJson.Read<CancelScanArgs>(args),
        Operation.PrepareCleanup => StrictJson.Read<PrepareCleanupArgs>(args),
        _ => throw new JsonException("Unsupported operation.")
    };

    public static Task WriteSuccessAsync(Stream stream, PipeRequest request, IResult result, CancellationToken token)
    {
        Require(request.Sequence > 0 && ContractValidation.OperationOf(request.Arguments) == request.Operation
            && ContractValidation.IsResult(request.Operation, result, DateTimeOffset.UtcNow)
            && ContractValidation.MatchesRequest(request.Arguments, result));
        return WriteAsync(stream, FrameKind.Reply, new ReplyBody(request.Sequence, request.Operation,
            StrictJson.Element<object>(result)), token);
    }

    public static Task WriteErrorAsync(Stream stream, PipeRequest request, ErrorCode error, CancellationToken token)
    {
        Require(request.Sequence > 0 && ContractValidation.OperationOf(request.Arguments) == request.Operation
            && Enum.IsDefined(error));
        return WriteAsync(stream, FrameKind.Reply, new ReplyBody(request.Sequence, request.Operation, Error: error), token);
    }

    public static async Task<Outcome<T>> ReadReplyAsync<T>(Stream stream, int sequence, IArguments args,
        CancellationToken token) where T : class, IResult
    {
        var frame = await ReadAsync(stream, token).ConfigureAwait(false);
        Require(frame.Kind == FrameKind.Reply);
        var reply = StrictJson.Read<ReplyBody>(frame.Body);
        var operation = ContractValidation.OperationOf(args);
        Require(sequence > 0 && reply.Sequence == sequence && reply.Operation == operation);
        var hasResult = frame.Body.TryGetProperty("result", out _);
        var hasError = frame.Body.TryGetProperty("error", out _);
        if (hasError)
        {
            Require(!hasResult && reply.Error.HasValue);
            return Outcome<T>.Failure(reply.Error!.Value);
        }
        Require(hasResult);
        var result = StrictJson.Read<T>(reply.Result);
        Require(ContractValidation.IsResult(operation, result, DateTimeOffset.UtcNow)
            && ContractValidation.MatchesRequest(args, result));
        return Outcome<T>.Success(result);
    }

    private static async Task<Frame> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(uint)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        Require(size is > 0 and <= Limits.FrameBytes);
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        using var json = StrictJson.Parse(bytes);
        var frame = StrictJson.Read<Frame>(json.RootElement);
        Require(frame.Version == Limits.Version && frame.Body.ValueKind == JsonValueKind.Object);
        return frame;
    }

    private static async Task WriteAsync<T>(Stream stream, FrameKind kind, T body, CancellationToken token)
    {
        var bytes = StrictJson.Encode(new Frame(Limits.Version, kind, StrictJson.Element(body)));
        Require(bytes.Length is > 0 and <= Limits.FrameBytes);
        var header = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static bool IsRejection(ErrorCode code) =>
        code is ErrorCode.ACCESS_DENIED or ErrorCode.APP_UNAVAILABLE or ErrorCode.LIMIT_EXCEEDED;

    private static void Require(bool condition)
    {
        if (!condition)
            throw new JsonException("Invalid v1 pipe message.");
    }
}

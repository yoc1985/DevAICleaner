using System.Buffers.Binary;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;
using static DevAICleaner.Mcp.Contracts.CleanupDraft.CleanupRequestContract;

namespace DevAICleaner.Mcp.Contracts.CleanupDraft;

/// <summary>Isolated codec; it does not listen, connect, pair, grant, or perform any action.</summary>
public static class CleanupRequestWire
{
    private const int DraftVersion = 2;
    private const string Request = "request";
    private const string Reply = "reply";
    private sealed record Frame(int Version, int Sequence, string Kind, string Operation, JsonElement Payload);

    public static Task WriteRequestAsync(Stream stream, int sequence, CleanupCall call, CancellationToken token) =>
        WriteAsync(stream, new(DraftVersion, sequence, Request, CleanupRequestContract.Operation(call),
            WriteArguments(call)), token);

    public static async Task<CleanupCall> ReadRequestAsync(Stream stream, int sequence, CancellationToken token)
    {
        var frame = await ReadAsync(stream, sequence, Request, token).ConfigureAwait(false);
        return ReadArguments(frame.Operation, frame.Payload);
    }

    public static Task WriteReplyAsync(Stream stream, int sequence, CleanupCall call, CleanupReply reply,
        CancellationToken token)
    {
        Require(Matches(call, reply));
        return WriteAsync(stream, new(DraftVersion, sequence, Reply, CleanupRequestContract.Operation(call),
            StrictJson.Element<object>(reply)), token);
    }

    public static async Task<CleanupReply> ReadReplyAsync(Stream stream, int sequence, CleanupCall call,
        CancellationToken token)
    {
        Require(IsValid(call));
        var frame = await ReadAsync(stream, sequence, Reply, token).ConfigureAwait(false);
        Require(frame.Operation == CleanupRequestContract.Operation(call));
        return ReadResult(call, frame.Payload);
    }

    private static async Task<Frame> ReadAsync(Stream stream, int sequence, string kind, CancellationToken token)
    {
        Require(sequence > 0);
        var header = new byte[sizeof(uint)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        Require(size is > 0 and <= Limits.FrameBytes);
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        using var json = StrictJson.Parse(bytes);
        var frame = StrictJson.Read<Frame>(json.RootElement);
        Require(frame.Version == DraftVersion && frame.Sequence == sequence && frame.Kind == kind
            && frame.Payload.ValueKind == JsonValueKind.Object);
        return frame;
    }

    private static async Task WriteAsync(Stream stream, Frame frame, CancellationToken token)
    {
        Require(frame.Sequence > 0);
        var bytes = StrictJson.Encode(frame);
        Require(bytes.Length is > 0 and <= Limits.FrameBytes);
        var header = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}

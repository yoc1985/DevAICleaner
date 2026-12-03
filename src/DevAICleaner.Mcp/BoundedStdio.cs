using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DevAICleaner.Mcp.Contracts.V1;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace DevAICleaner.Mcp;

// The SDK's stock stream transport reads a whole line before validation and dispatches eagerly.
// Keep byte framing, admission and error redaction outside the SDK message reader.
internal sealed class BoundedStdio(Stream input, Stream output, TimeProvider time, CancellationTokenSource lifetime) : ITransport
{
    private const int InvalidRequest = -32600, ParseError = -32700, MethodNotFound = -32601,
        InvalidParams = -32602, InternalError = -32603, NotReady = -32001, LimitExceeded = -32002;
    private readonly SemaphoreSlim wire = new(1, 1);
    private readonly Channel<JsonRpcMessage> channel = Channel.CreateBounded<JsonRpcMessage>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private readonly RollingAdmission admission = new(time);
    private Active? active;
    private Stage stage;
    private int stopped;

    private enum Stage { AwaitInitialize, AwaitInitialized, Ready }
    private sealed record Active(RequestId Id, string Method, CancellationTokenSource Cancellation, IArguments? Arguments);

    public string? SessionId => null;
    public ChannelReader<JsonRpcMessage> MessageReader => channel.Reader;
    public CancellationToken Lifetime { get; } = lifetime.Token;

    internal async Task ReceiveAsync()
    {
        var frames = new BoundedLines(input);
        try
        {
            while (await frames.ReadAsync(Lifetime).ConfigureAwait(false) is { } bytes)
            {
                var admitted = admission.TryAdmit();
                await wire.WaitAsync(Lifetime).ConfigureAwait(false);
                try
                {
                    if (!await ReceiveFrameAsync(bytes, admitted).ConfigureAwait(false))
                        break;
                }
                finally { wire.Release(); }
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (IOException) { }
        finally { Stop(); }
    }

    private async Task<bool> ReceiveFrameAsync(ReadOnlyMemory<byte> bytes, bool admitted)
    {
        JsonDocument parsed;
        try { parsed = StrictJson.Parse(bytes); }
        catch (JsonException)
        {
            if (admitted)
                await ErrorAsync(default, ParseError, "Mensaje JSON inválido.").ConfigureAwait(false);
            return admitted;
        }
        using (parsed)
        {
            var root = parsed.RootElement;
            if (!Shape(root, "jsonrpc", "id", "method", "params") || Text(Property(root, "jsonrpc")) != "2.0"
                || Text(Property(root, "method")) is not { Length: > 0 and <= 64 } method)
            {
                if (admitted)
                    await ErrorAsync(default, InvalidRequest, "Solicitud inválida.").ConfigureAwait(false);
                return admitted;
            }

            var rawId = Property(root, "id");
            var args = Property(root, "params");
            if (rawId.ValueKind == JsonValueKind.Undefined)
            {
                if (admitted)
                    await OnNotificationAsync(method, args).ConfigureAwait(false);
                return admitted;
            }

            if (!TryId(rawId, out var id))
            {
                if (admitted)
                    await ErrorAsync(default, InvalidRequest, "Identificador de solicitud inválido.").ConfigureAwait(false);
                return admitted;
            }
            if (!admitted)
            {
                await ErrorAsync(active?.Id == id ? default : id, LimitExceeded, "LIMIT_EXCEEDED").ConfigureAwait(false);
                return false; // no continued parsing/scheduling after budget exhaustion
            }
            if (args.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) || !ValidMetadata(args))
            {
                await ErrorAsync(active?.Id == id ? default : id, InvalidParams, "Parámetros inválidos.").ConfigureAwait(false);
                return true;
            }
            if (active is not null)
            {
                await ErrorAsync(active.Id == id ? default : id, LimitExceeded, "LIMIT_EXCEEDED").ConfigureAwait(false);
                return true;
            }
            var error = CheckRequest(method, args);
            if (error is { } refusal)
            {
                await ErrorAsync(id, refusal.Code, refusal.Message).ConfigureAwait(false);
                return true;
            }

            // Project a fresh SDK message, never deserialize an input frame with the SDK converter.
            JsonObject? parameters = null;
            IArguments? toolArguments = null;
            if (method == "initialize")
            {
                parameters = new JsonObject
                {
                    ["protocolVersion"] = Text(Property(args, "protocolVersion")),
                    ["clientInfo"] = new JsonObject { ["name"] = "Local MCP Client", ["version"] = "1" },
                    ["capabilities"] = new JsonObject()
                };
            }
            else if (method == "tools/call")
            {
                var name = Text(Property(args, "name"))!;
                var fields = Property(args, "arguments");
                if (Tools.ValidateCall(name, fields, out toolArguments) is { } denied)
                {
                    await WriteAsync(new JsonRpcResponse
                    {
                        Id = id,
                        Result = JsonSerializer.SerializeToNode(Tools.Error(denied), McpJsonUtilities.ProtocolOptions)
                    }).ConfigureAwait(false);
                    return true;
                }
                // Every nested field just passed the exact typed contract; preserve optional-field
                // presence. Clone that object alone so the SDK never sees extension metadata.
                parameters = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = fields.ValueKind == JsonValueKind.Undefined ? new JsonObject() : JsonObject.Create(fields.Clone())
                };
            }
            var request = new JsonRpcRequest { Id = id, Method = method, Params = parameters };
            active = new(id, method, CancellationTokenSource.CreateLinkedTokenSource(Lifetime), toolArguments);
            if (!channel.Writer.TryWrite(request))
            {
                active.Cancellation.Dispose();
                active = null;
                return false;
            }
            return true;
        }
    }

    private (int Code, string Message)? CheckRequest(string method, JsonElement args)
    {
        switch (method)
        {
            case "initialize":
                if (stage != Stage.AwaitInitialize)
                    return (InvalidRequest, "La sesión ya se inicializó.");
                var client = Property(args, "clientInfo");
                if (!Shape(args, "protocolVersion", "capabilities", "clientInfo", "_meta")
                    || Text(Property(args, "protocolVersion")) is not { Length: 10 } protocol
                    || !DateOnly.TryParseExact(protocol, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out _)
                    || Property(args, "capabilities").ValueKind != JsonValueKind.Object
                    || !ValidClientInfo(client))
                    return (InvalidParams, "Inicialización inválida.");
                return null;
            case "ping":
            case "tools/list":
                if (args.ValueKind != JsonValueKind.Undefined && !Shape(args, "_meta"))
                    return (InvalidParams, "Parámetros inválidos.");
                break;
            case "tools/call":
                if (!Shape(args, "name", "arguments", "_meta")
                    || Text(Property(args, "name")) is not { Length: > 0 and <= 64 }
                    || Property(args, "arguments").ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
                    return (InvalidParams, "Parámetros de herramienta inválidos.");
                break;
            default:
                return (MethodNotFound, "Método no disponible.");
        }
        if (method != "ping" && stage != Stage.Ready)
            return (NotReady, "La sesión no se inicializó.");
        return null;
    }

    private async Task OnNotificationAsync(string method, JsonElement args)
    {
        if (method == "notifications/initialized" && stage == Stage.AwaitInitialized
            && (args.ValueKind == JsonValueKind.Undefined || Shape(args, "_meta") && ValidMetadata(args)))
        {
            stage = Stage.Ready;
        }
        else if (method == "notifications/cancelled" && active is { Method: "tools/call" } request
            && Shape(args, "requestId", "reason", "_meta") && ValidMetadata(args)
            && Property(args, "reason").ValueKind is JsonValueKind.Undefined or JsonValueKind.String
            && TryId(Property(args, "requestId"), out var id)
            && request.Id == id)
        {
            await request.Cancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    internal (IArguments Arguments, CancellationToken Token)? GetToolCall(RequestId id) =>
        active is { Arguments: { } args } call && call.Id == id ? (args, call.Cancellation.Token) : null;

    public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        await wire.WaitAsync(Lifetime).ConfigureAwait(false);
        try
        {
            // No unsolicited SDK notifications, callbacks or SDK error details on stdout.
            if (active is not { } current || message is not JsonRpcMessageWithId withId || current.Id != withId.Id)
                return;
            switch (message)
            {
                case JsonRpcResponse:
                    await WriteAsync(message).ConfigureAwait(false);
                    if (current.Method == "initialize")
                        stage = Stage.AwaitInitialized;
                    break;
                case JsonRpcError:
                    await ErrorAsync(current.Id, InternalError, "No se pudo procesar la solicitud.").ConfigureAwait(false);
                    break;
                default: return;
            }
            current.Cancellation.Dispose();
            active = null;
        }
        finally { wire.Release(); }
    }

    private Task ErrorAsync(RequestId id, int code, string message) => WriteAsync(new JsonRpcError
    {
        Id = id,
        Error = new() { Code = code, Message = message }
    });

    private async Task WriteAsync(JsonRpcMessage message)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.ProtocolOptions);
        if (payload.Length > Limits.FrameBytes)
        {
            Stop();
            throw new IOException("Response exceeded the wire limit.");
        }

        var line = new byte[payload.Length + 1];
        payload.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        writeDeadline.CancelAfter(Limits.ExchangeTime);
        try
        {
            await output.WriteAsync(line, writeDeadline.Token).AsTask().WaitAsync(writeDeadline.Token).ConfigureAwait(false);
            await output.FlushAsync(writeDeadline.Token).WaitAsync(writeDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            Stop(); // never continue after a possibly partial stdout frame
            throw;
        }
    }

    internal void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0)
        {
            try { lifetime.Cancel(); }
            finally { channel.Writer.TryComplete(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await wire.WaitAsync().ConfigureAwait(false);
        try
        {
            active?.Cancellation.Dispose();
            active = null;
        }
        finally { wire.Release(); }
    }

    private static bool TryId(JsonElement element, out RequestId id)
    {
        id = default;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number))
        {
            id = new(number);
            return true;
        }
        // Keep correlation strings bounded and non-path-like; arbitrary client text is not echoed.
        if (Text(element) is { Length: > 0 and <= 36 } text
            && (text.Length <= 20 && text.All(char.IsAsciiDigit) || Guid.TryParseExact(text, "D", out _)))
        {
            id = new(text);
            return true;
        }
        return false;
    }

    private static bool Shape(JsonElement obj, params string[] fields) =>
        obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().All(p => fields.Contains(p.Name));

    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ValidMetadata(JsonElement args) =>
        Property(args, "_meta").ValueKind is JsonValueKind.Object or JsonValueKind.Undefined;

    private static bool ValidClientInfo(JsonElement info)
    {
        if (!Shape(info, "name", "version", "title", "description", "websiteUrl", "icons")
            || Text(Property(info, "name")) is not { Length: > 0 and <= 128 }
            || Text(Property(info, "version")) is not { Length: > 0 and <= 64 }
            || !OptionalText(info, "title") || !OptionalText(info, "description") || !OptionalText(info, "websiteUrl"))
            return false;
        var icons = Property(info, "icons");
        return icons.ValueKind == JsonValueKind.Undefined ||
            icons.ValueKind == JsonValueKind.Array && icons.EnumerateArray().All(ValidIcon);
    }

    private static bool ValidIcon(JsonElement icon)
    {
        if (!Shape(icon, "src", "mimeType", "sizes", "theme")
            || Text(Property(icon, "src")) is not { Length: > 0 } || !OptionalText(icon, "mimeType"))
            return false;
        var sizes = Property(icon, "sizes");
        var theme = Property(icon, "theme");
        return (sizes.ValueKind == JsonValueKind.Undefined ||
            sizes.ValueKind == JsonValueKind.Array && sizes.EnumerateArray().All(size => size.ValueKind == JsonValueKind.String))
            && (theme.ValueKind == JsonValueKind.Undefined || Text(theme) is "light" or "dark");
    }

    private static bool OptionalText(JsonElement obj, string name) =>
        Property(obj, name).ValueKind is JsonValueKind.String or JsonValueKind.Undefined;
}

internal sealed class RollingAdmission(TimeProvider time)
{
    private readonly Queue<long> admitted = new(Limits.RequestsPerWindow);

    // Called only by the input pump. A bucket at exactly 60 seconds is outside the window.
    internal bool TryAdmit()
    {
        var now = time.GetTimestamp();
        while (admitted.TryPeek(out var oldest) && time.GetElapsedTime(oldest, now) >= Limits.RequestWindow)
            admitted.Dequeue();
        if (admitted.Count == Limits.RequestsPerWindow)
            return false;
        admitted.Enqueue(now);
        return true;
    }
}

internal sealed class BoundedLines(Stream stream)
{
    private readonly byte[] readAhead = new byte[4096];
    private readonly byte[] frame = new byte[Limits.FrameBytes];
    private int start, end;

    // Result is borrowed until the next call. Null means EOF (including a partial line) or oversize.
    internal async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(CancellationToken token)
    {
        var written = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (start == end)
            {
                end = await stream.ReadAsync(readAhead, token).ConfigureAwait(false);
                start = 0;
                if (end == 0)
                    return null;
            }
            var lf = Array.IndexOf(readAhead, (byte)'\n', start, end - start);
            var count = (lf < 0 ? end : lf) - start;
            if (count > frame.Length - written)
                return null;
            Array.Copy(readAhead, start, frame, written, count);
            written += count;
            start += count;
            if (lf >= 0)
            {
                start++;
                return frame.AsMemory(0, written);
            }
        }
    }
}

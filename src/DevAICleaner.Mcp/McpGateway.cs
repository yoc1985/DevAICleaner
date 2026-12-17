using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DevAICleaner.Mcp;

internal static class McpProcess
{
    internal static async Task<int> RunAsync(NamedPipeGateway app)
    {
        try
        {
            await using var connection = app;
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            await McpGateway.RunAsync(stdin, stdout, connection, Console.Error).ConfigureAwait(false);
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("No se pudo completar la sesión local de DevAICleaner.");
            return 1;
        }
    }
}

internal static class McpGateway
{
    internal const string ProtocolVersion = "2025-11-25";

    internal static async Task RunAsync(Stream stdin, Stream stdout, IAppGateway app, TextWriter diagnostics,
        CancellationToken token = default, TimeProvider? time = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var wire = new BoundedStdio(stdin, stdout, time ?? TimeProvider.System, lifetime);
        var tools = new Tools(app, diagnostics);
        await using var server = McpServer.Create(wire, new McpServerOptions
        {
            ProtocolVersion = ProtocolVersion,
            ScopeRequests = false,
            ServerInfo = new() { Name = "DevAICleaner", Version = "1" },
            Handlers = new()
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools.List() }),
                CallToolHandler = (request, _) => wire.GetToolCall(request.JsonRpcRequest.Id) is { } call
                    ? tools.CallAsync(call.Arguments, call.Token)
                    : ValueTask.FromResult(Tools.Error(ErrorCode.APP_UNAVAILABLE))
            }
        });

        var sdk = server.RunAsync(wire.Lifetime);
        var receive = wire.ReceiveAsync();
        try
        {
            var finished = await Task.WhenAny(sdk, receive).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (wire.Lifetime.IsCancellationRequested) { }
        finally
        {
            wire.Stop();
            // SDK drains handlers before returning. Do not wait on a synchronous Windows stdio
            // read the runtime cannot interrupt; this process owns no remaining IPC by exit.
            try { await sdk.ConfigureAwait(false); }
            catch (OperationCanceledException) when (wire.Lifetime.IsCancellationRequested) { }
        }
    }
}

internal sealed class Tools(IAppGateway app, TextWriter diagnostics)
{
    private sealed record Entry(Operation Operation, string Name, string Description, JsonElement Schema);
    private static readonly JsonElement EmptyArgs = StrictJson.Element(new { });

    private static readonly Entry[] Catalog =
    [
        new(Operation.ListRoots, "cleaner_list_roots", "Lista los identificadores y las etiquetas de las raíces compartidas.",
            Schema([], new())),
        new(Operation.StartScan, "cleaner_start_scan", "Inicia una inspección de solo lectura en las raíces compartidas indicadas.",
            Schema(["rootIds", "mode"], new()
            {
                ["rootIds"] = Ids(Limits.SharedRoots), ["mode"] = new { type = "string", @enum = new[] { "development", "general" } }
            })),
        new(Operation.ScanStatus, "cleaner_scan_status", "Consulta el estado, el progreso y los conteos de una inspección propia.",
            Schema(["scanId"], new() { ["scanId"] = Id() })),
        new(Operation.ListCandidates, "cleaner_list_candidates", "Lista una página de candidatos sin revelar nombres ni rutas. El reciclaje no está disponible.",
            Schema(["scanId"], new() { ["scanId"] = Id(), ["cursor"] = Id() })),
        new(Operation.CancelScan, "cleaner_cancel_scan", "Solicita cancelar una inspección propia. No modifica archivos.",
            Schema(["scanId"], new() { ["scanId"] = Id() })),
        new(Operation.PrepareCleanup, "cleaner_prepare_cleanup",
            "Envía una propuesta temporal para revisión en la aplicación. No selecciona, autoriza, mueve ni recicla archivos.",
            Schema(["scanId", "candidateIds"], new() { ["scanId"] = Id(), ["candidateIds"] = Ids(Limits.ProposalIds) }))
    ];

    internal static IList<Tool> List() => Catalog.Select(item => new Tool
    {
        Name = item.Name, Description = item.Description, InputSchema = item.Schema
    }).ToArray();

    internal static ErrorCode? ValidateCall(string name, JsonElement fields, out IArguments? arguments)
    {
        arguments = null;
        if (Catalog.FirstOrDefault(e => e.Name == name) is not { } entry)
            return ErrorCode.INVALID_ARGUMENT;
        try
        {
            var json = fields.ValueKind == JsonValueKind.Undefined ? EmptyArgs : fields;
            if (entry.Operation == Operation.ListCandidates && json.TryGetProperty("cursor", out var cursor)
                && cursor.ValueKind != JsonValueKind.String)
                return ErrorCode.INVALID_ARGUMENT;
            var typed = PipeWire.ReadArguments(entry.Operation, json);
            if (ContractValidation.Check(typed) is { } invalid)
                return invalid;
            arguments = typed;
            return null;
        }
        catch (JsonException) { return ErrorCode.INVALID_ARGUMENT; }
    }

    internal async ValueTask<CallToolResult> CallAsync(IArguments arguments, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Error(ErrorCode.APP_UNAVAILABLE);

        try
        {
            return arguments switch
            {
                ListRootsArgs a => Project(a, await app.ListRootsAsync(a, token).ConfigureAwait(false)),
                StartScanArgs a => Project(a, await app.StartScanAsync(a, token).ConfigureAwait(false)),
                ScanStatusArgs a => Project(a, await app.ScanStatusAsync(a, token).ConfigureAwait(false)),
                ListCandidatesArgs a => Project(a, await app.ListCandidatesAsync(a, token).ConfigureAwait(false)),
                CancelScanArgs a => Project(a, await app.CancelScanAsync(a, token).ConfigureAwait(false)),
                PrepareCleanupArgs a => Project(a, await app.PrepareCleanupAsync(a, token).ConfigureAwait(false)),
                _ => Error(ErrorCode.INVALID_ARGUMENT)
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Error(ErrorCode.APP_UNAVAILABLE);
        }
        catch (Exception)
        {
            await diagnostics.WriteLineAsync("Error en el enlace local de DevAICleaner.").ConfigureAwait(false);
            return Error(ErrorCode.APP_UNAVAILABLE);
        }
    }

    private static CallToolResult Project<T>(IArguments args, Outcome<T> result) where T : class, IResult
    {
        if (result.Error is { } error && Enum.IsDefined(error))
            return Error(error);
        return result.Value is { } data && ContractValidation.IsResult(ContractValidation.OperationOf(args), data, DateTimeOffset.UtcNow)
            && ContractValidation.MatchesRequest(args, data)
            ? new()
            {
                IsError = false,
                Content = [new TextContentBlock
                {
                    Text = data is ListCandidatesResult
                        ? "estimatedBytes indica el tamaño lógico de cada hallazgo en bytes, no el espacio que se puede recuperar. " +
                          "Si nextCursor no es nulo, hay más resultados."
                        : "Consulta los datos estructurados."
                }],
                StructuredContent = StrictJson.Element(new { version = Limits.Version, recyclingAvailable = false, data })
            }
            : Error(ErrorCode.APP_UNAVAILABLE);
    }

    internal static CallToolResult Error(ErrorCode code) => new()
    {
        IsError = true, Content = [new TextContentBlock { Text = code.ToString() }],
        StructuredContent = StrictJson.Element(new { version = Limits.Version, recyclingAvailable = false, error = code })
    };

    private static JsonElement Schema(string[] required, Dictionary<string, object> properties) =>
        StrictJson.Element(new { type = "object", properties, required, additionalProperties = false });

    private static object Id() => new
    {
        type = "string", pattern = "^[0-9a-f]{32}$", minLength = Limits.IdLength, maxLength = Limits.IdLength
    };

    private static object Ids(int max) =>
        new { type = "array", items = Id(), minItems = 1, maxItems = max, uniqueItems = true };
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevAICleaner.Mcp.Contracts.V1;

public static class StrictJson
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > Limits.FrameBytes)
            throw new JsonException("Invalid message size.");
        try { _ = Utf8.GetCharCount(bytes.Span); }
        catch (DecoderFallbackException) { throw new JsonException("Invalid UTF-8."); }

        var json = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 16 });
        try { ValidateStrings(json.RootElement); }
        catch
        {
            json.Dispose();
            throw;
        }
        return json;
    }

    public static T Read<T>(JsonElement element) where T : notnull =>
        element.Deserialize<T>(Options) ?? throw new JsonException("Missing payload.");

    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    private static void ValidateStrings(JsonElement item)
    {
        // JsonDocument doesn't eagerly materialize string values. Reject invalid escaped surrogate pairs
        // even in ignored metadata before handing the document to a second JSON implementation.
        try
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String: _ = item.GetString(); break;
                case JsonValueKind.Object:
                    foreach (var member in item.EnumerateObject())
                    {
                        _ = member.Name;
                        ValidateStrings(member.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var entry in item.EnumerateArray())
                        ValidateStrings(entry);
                    break;
            }
        }
        catch (InvalidOperationException) { throw new JsonException("Invalid JSON string."); }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false,
            MaxDepth = 16
        };
        options.Converters.Add(new IdConverter());
        options.Converters.Add(new ExactEnum<FrameKind>());
        options.Converters.Add(new ExactEnum<Operation>());
        options.Converters.Add(new ExactEnum<ErrorCode>(name => name));
        options.Converters.Add(new ExactEnum<ScanMode>());
        options.Converters.Add(new ExactEnum<ScanState>());
        options.Converters.Add(new ExactEnum<CandidateRisk>());
        options.Converters.Add(new ExactEnum<CandidateRule>(name => name == nameof(CandidateRule.DotnetObj)
            ? "dotnet_obj" : "user_temp_files"));
        options.Converters.Add(new ExactEnum<CandidateReason>());
        return options;
    }

    private sealed class IdConverter : JsonConverter<OpaqueId>
    {
        public override OpaqueId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { } value && ContractValidation.IsId(value)
                ? new(value) : throw new JsonException("Invalid opaque ID.");

        public override void Write(Utf8JsonWriter writer, OpaqueId id, JsonSerializerOptions options)
        {
            if (!ContractValidation.IsId(id.Value))
                throw new JsonException("Invalid opaque ID.");
            writer.WriteStringValue(id.Value);
        }
    }

    private sealed class ExactEnum<T>(Func<string, string>? wireName = null) : JsonConverter<T> where T : struct, Enum
    {
        private readonly Dictionary<T, string> names = Enum.GetValues<T>().ToDictionary(value => value,
            value => (wireName ?? JsonNamingPolicy.CamelCase.ConvertName)(value.ToString()));

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                foreach (var (value, name) in names)
                    if (reader.ValueTextEquals(name))
                        return value;
            throw new JsonException("Unrecognized enum value.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(names.TryGetValue(value, out var name) ? name
                : throw new JsonException("Unrecognized enum value."));
    }
}

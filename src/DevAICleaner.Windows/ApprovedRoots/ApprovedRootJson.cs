using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.ApprovedRoots;

namespace DevAICleaner.Windows.ApprovedRoots;

internal sealed class UnsupportedApprovedRootVersionException : Exception;

internal static class ApprovedRootJson
{
    internal const int MaxRoots = 32;
    internal const int MaxBytes = 512 * 1024;
    private const int Version = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool TryCanonical(string? input, out ScanPath path) =>
        ScanPath.TryParse(input, false, out path) && input == path.Value;

    internal static ImmutableArray<ApprovedRoot> Order(IEnumerable<ApprovedRoot> roots) =>
        [.. roots.OrderBy(entry => entry.Path, StringComparer.Ordinal)];

    internal static ImmutableArray<ApprovedRoot> Read(byte[] bytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            return Parse(bytes);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DecoderFallbackException)
        {
            throw new JsonException("Invalid registry JSON text.", ex);
        }
    }

    private static ImmutableArray<ApprovedRoot> Parse(byte[] bytes)
    {
        // ReadStableBytes enforces MaxBytes before allocating. No implicit defaults or
        // extension fields: all properties must appear exactly once.
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        var top = Fields(json.RootElement, "schemaVersion", "roots");
        if (!IsNumber(top["schemaVersion"]) || !top["schemaVersion"].TryGetInt32(out var version))
            throw new JsonException();
        if (version != Version)
            throw new UnsupportedApprovedRootVersionException();
        var roots = top["roots"];
        if (roots.ValueKind != JsonValueKind.Array || roots.GetArrayLength() > MaxRoots)
            throw new JsonException();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        var identities = new HashSet<FileIdentity>();
        var entries = ImmutableArray.CreateBuilder<ApprovedRoot>(roots.GetArrayLength());
        foreach (var root in roots.EnumerateArray())
        {
            var fields = Fields(root, "id", "path", "volume", "serial", "file", "created");
            var id = ReadGuid(fields["id"]);
            var path = String(fields["path"]);
            if (!TryCanonical(path, out _) || !paths.Add(path) || !ids.Add(id) ||
                !IsNumber(fields["serial"]) || !fields["serial"].TryGetUInt64(out var serial) ||
                !IsNumber(fields["created"]) || !fields["created"].TryGetInt64(out var created) ||
                created <= 0 || created > DateTime.MaxValue.ToFileTimeUtc())
                throw new JsonException();
            var identity = new FileIdentity(ReadGuid(fields["volume"]), serial, ReadGuid(fields["file"]));
            if (!identities.Add(identity))
                throw new JsonException();
            entries.Add(new(id, path, identity, created));
        }
        return Order(entries);
    }

    internal static byte[] Write(ImmutableArray<ApprovedRoot> roots)
    {
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", Version);
            json.WriteStartArray("roots");
            foreach (var entry in roots)
            {
                json.WriteStartObject();
                json.WriteString("id", entry.Id);
                json.WriteString("path", entry.Path);
                json.WriteString("volume", entry.Identity.VolumeId);
                json.WriteNumber("serial", entry.Identity.VolumeSerial);
                json.WriteString("file", entry.Identity.FileId);
                json.WriteNumber("created", entry.Created);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        if (bytes.Length > MaxBytes)
            throw new JsonException();
        return bytes.ToArray();
    }

    private static bool IsNumber(JsonElement value) => value.ValueKind == JsonValueKind.Number;
    private static string String(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new JsonException();
    private static Guid ReadGuid(JsonElement value) =>
        Guid.TryParseExact(String(value), "D", out var guid) && guid != Guid.Empty ? guid : throw new JsonException();

    private static Dictionary<string, JsonElement> Fields(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in obj.EnumerateObject())
            if (!names.Contains(field.Name, StringComparer.Ordinal) || !fields.TryAdd(field.Name, field.Value))
                throw new JsonException();
        return fields.Count == names.Length ? fields : throw new JsonException();
    }
}

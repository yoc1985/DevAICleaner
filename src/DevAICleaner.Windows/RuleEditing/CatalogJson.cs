using System.Text;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;

namespace DevAICleaner.Windows.RuleEditing;

internal sealed class UnsupportedCatalogVersionException : Exception;

internal static class CatalogJson
{
    private static readonly JsonSerializerOptions Options = new(StrictJson.Options)
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ReadOnlyMemory<byte> RemoveBom(byte[] bytes)
    {
        var json = bytes.AsMemory();
        if (json.Span.StartsWith("\uFEFF"u8))
            json = json[3..];
        _ = StrictUtf8.GetCharCount(json.Span);
        return json;
    }

    internal static ScanSettings ReadLegacy(byte[] bytes)
    {
        try { return ScanSettings.Parse(RemoveBom(bytes).Span); }
        catch (InvalidOperationException ex) { throw new JsonException("Invalid legacy JSON text.", ex); }
    }

    internal static DetectionCatalog Read(byte[] bytes, ScanSettings legacy)
    {
        var data = ReadV2(bytes);
        if (data is not
            {
                FactoryCatalogVersion: not null, Rules: { Length: <= DetectionCatalog.MaxRules },
                LegacyDisabledRuleIds: not null, LegacyProtectedPaths: not null,
                AdditionalProtectedPaths: { Length: <= DetectionCatalog.MaxProtectedPaths }
            } || !Guid.TryParseExact(data.Revision, "D", out var revision) || revision == Guid.Empty)
            throw new JsonException("Invalid catalog.");
        if (data.FactoryCatalogVersion != ScanCatalog.Factory.Version)
            throw new UnsupportedCatalogVersionException();

        var inherited = ScanSettings.FromRestrictions(data.LegacyDisabledRuleIds, data.LegacyProtectedPaths);
        return DetectionCatalog.FromStored(data.Rules.Select(ReadRule).ToArray(), inherited, legacy,
            data.AdditionalProtectedPaths);
    }

    private static FileV2? ReadV2(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(RemoveBom(bytes),
                new JsonDocumentOptions { MaxDepth = Options.MaxDepth, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var schema))
                throw new JsonException("Missing or invalid catalog schema version.");
            if (schema != DetectionCatalog.CurrentSchemaVersion)
                throw new UnsupportedCatalogVersionException();
            return root.Deserialize<FileV2>(Options);
        }
        catch (InvalidOperationException ex)
        {
            // System.Text.Json can throw this while unescaping an incomplete surrogate,
            // including while checking property names for duplicates.
            throw new JsonException("Invalid catalog JSON text.", ex);
        }
    }

    internal static byte[] Write(DetectionCatalog catalog)
    {
        var rules = catalog.Rules.Select(rule => new RuleV2(rule.Id, rule.Enabled, rule.IsFactory ? null :
            new(rule.Definition.Mode.ToString(), rule.Definition.Kind.ToString(), rule.Definition.Category,
                rule.Definition.Target, rule.Definition.MinAgeHoursExclusive, rule.Definition.MaxDepth))).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(
            new FileV2(DetectionCatalog.CurrentSchemaVersion, ScanCatalog.Factory.Version, Guid.NewGuid().ToString("D"),
                catalog.InheritedRestrictions.DisabledRuleIds.ToArray(), catalog.InheritedRestrictions.ProtectedPaths.ToArray(),
                catalog.AdditionalProtectedPaths.ToArray(), rules), Options);
    }

    private static DetectionRule ReadRule(RuleV2? rule)
    {
        if (rule?.Id is not { } id)
            throw new JsonException("Missing rule or rule ID.");
        if (rule.Definition is { } definition)
            return DetectionRule.FromCustom(id, new(ReadEnum<CleanMode>(definition.Mode), ReadEnum<RuleMatchKind>(definition.Kind),
                definition.Category, definition.Target, definition.MinAgeHoursExclusive, definition.MaxDepth), rule.Enabled);

        var factory = DetectionCatalog.Factory.Rules.FirstOrDefault(entry => entry.Id == id)
            ?? throw new JsonException("Unknown factory rule reference.");
        return factory.WithEnabled(rule.Enabled);
    }

    private static T ReadEnum<T>(string? text) where T : struct, Enum =>
        text is not null && Enum.TryParse<T>(text, out var value) && Enum.GetName(value) == text
            ? value : throw new JsonException("Unsupported enum value.");

    private sealed record FileV2(int SchemaVersion, string FactoryCatalogVersion, string Revision,
        string[] LegacyDisabledRuleIds, string[] LegacyProtectedPaths, string[] AdditionalProtectedPaths, RuleV2[] Rules);
    private sealed record RuleV2(string Id, bool Enabled, DefinitionV2? Definition);
    private sealed record DefinitionV2(string Mode, string Kind, string Category, string Target, int MinAgeHoursExclusive, int MaxDepth);
}

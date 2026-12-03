using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevAICleaner.Core;

public sealed class ScanRule
{
    internal ScanRule(string id, string category) => (Id, Category) = (id, category);

    public string Id { get; }
    public string Category { get; }
    public RiskLevel Risk => RiskLevel.Low;
}

public sealed class ScanCatalog
{
    private const string Resource = "DevAICleaner.FactoryRules.json";
    private static readonly Lazy<ScanCatalog> Embedded = new(LoadFactory);

    private ScanCatalog(string version, DevV1 development, TempV1 general)
    {
        Version = version;
        Development = new(development.Id, development.Category);
        General = new(general.Id, general.Category);
        MinimumTempAge = TimeSpan.FromHours(general.MinLastWriteAgeHoursExclusive);
        IntermediateDirectory = development.Match.Value;
        ProjectMarkerExtensions = [.. development.Context.MarkerFileGlobs.Select(glob => glob[1..])];
    }

    public static ScanCatalog Factory => Embedded.Value;
    public string Version { get; }
    public ScanRule Development { get; }
    public ScanRule General { get; }
    internal ScanRule For(CleanMode mode) => mode == CleanMode.General ? General : Development;
    internal TimeSpan MinimumTempAge { get; }
    internal string IntermediateDirectory { get; }
    internal ImmutableArray<string> ProjectMarkerExtensions { get; }

    private static ScanCatalog LoadFactory()
    {
        using var stream = typeof(ScanCatalog).Assembly.GetManifestResourceStream(Resource)
            ?? throw new JsonException("Missing factory catalog.");
        if (stream.Length is <= 0 or > 65_536)
            throw new JsonException("Invalid factory catalog size.");
        var catalog = JsonSerializer.Deserialize<CatalogV1>(stream, StrictJson.Options);
        if (catalog is not { SchemaVersion: 1, CatalogVersion: "1.0.0", Modes: not null }
            || catalog.Modes.AiDev?.Rules is not [var dev]
            || catalog.Modes.General?.Rules is not [var temp]
            || dev is not
            {
                Id: "dotnet_obj", Category: "dotnet", RiskLevel: "Low", Scope: "UserSelectedProjectRoots",
                Match: { Kind: "DirectoryName", Value: "obj" },
                Context: { MarkerDirectory: "DirectParent", MarkerFileGlobs: ["*.csproj", "*.vbproj", "*.fsproj"] },
                EligibilityPolicy: "RecognizedDotnetIntermediates", MaxAction: "RecycleVerifiedFilesOnly"
            }
            || temp is not
            {
                Id: "user_temp_files", Category: "userTemp", RiskLevel: "Low", Scope: "CurrentUserLocalTemp",
                Match: { Kind: "RegularFile" }, MinLastWriteAgeHoursExclusive: 24,
                EligibilityPolicy: "VerifiedStaleUserTempFile", MaxAction: "RecycleVerifiedFilesOnly"
            })
            throw new JsonException("Unsupported factory catalog.");

        return new(catalog.CatalogVersion, dev, temp);
    }

    private sealed record CatalogV1(int SchemaVersion, string CatalogVersion, ModesV1 Modes);
    private sealed record ModesV1(ModeV1<DevV1> AiDev, ModeV1<TempV1> General);
    private sealed record ModeV1<T>(T[] Rules);
    private sealed record DevV1(string Id, string Category, string RiskLevel, string Scope, DirMatch Match,
        ContextV1 Context, string EligibilityPolicy, string MaxAction);
    private sealed record TempV1(string Id, string Category, string RiskLevel, string Scope, FileMatch Match,
        int MinLastWriteAgeHoursExclusive, string EligibilityPolicy, string MaxAction);
    private sealed record DirMatch(string Kind, string Value);
    private sealed record FileMatch(string Kind);
    private sealed record ContextV1(string[] MarkerFileGlobs, string MarkerDirectory);
}

public sealed class ScanSettings
{
    internal const int MaxJsonBytes = 65_536;
    internal const int MaxProtectedPaths = 256;

    public static ScanSettings Default { get; } = new([], []);

    private ScanSettings(ImmutableArray<string> disabled, ImmutableArray<string> protections) =>
        (DisabledRuleIds, ProtectedPaths) = (disabled, protections);

    public ImmutableArray<string> DisabledRuleIds { get; }
    public ImmutableArray<string> ProtectedPaths { get; }

    public static ScanSettings Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            throw new JsonException("Settings exceed the size limit.");
        return Validate(JsonSerializer.Deserialize<SettingsV1>(json, StrictJson.Options));
    }

    internal static ScanSettings Parse(ReadOnlySpan<byte> json) =>
        Validate(JsonSerializer.Deserialize<SettingsV1>(json, StrictJson.Options));

    internal static ScanSettings FromRestrictions(string[] disabled, string[] protections) =>
        Validate(new(1, disabled, protections));

    private static ScanSettings Validate(SettingsV1? data)
    {
        if (data is not { SchemaVersion: 1, DisabledRuleIds: { Length: <= 2 }, ProtectedPaths: { Length: <= MaxProtectedPaths } }
            || data.DisabledRuleIds.Any(id => id is not ("dotnet_obj" or "user_temp_files"))
            || data.DisabledRuleIds.Distinct(StringComparer.Ordinal).Count() != data.DisabledRuleIds.Length)
            throw new JsonException("Unsupported settings.");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in data.ProtectedPaths)
        {
            if (!ScanPath.TryParse(path, allowVolume: true, out var parsed) || !paths.Add(parsed.Value))
                throw new JsonException("Invalid or duplicate protected path.");
        }
        return new([.. data.DisabledRuleIds], [.. paths]);
    }

    private sealed record SettingsV1(int SchemaVersion, string[] DisabledRuleIds, string[] ProtectedPaths);
}

internal static class StrictJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };
}

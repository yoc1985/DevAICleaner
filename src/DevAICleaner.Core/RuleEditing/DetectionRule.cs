namespace DevAICleaner.Core.RuleEditing;

public enum RuleMatchKind { DirectoryRoot, DirectoryName, FileNamePattern }
public enum RuleScope { SelectedRoots, DirectParentProjectMarker, CurrentUserLocalTemp }

/// <summary>Editable fields only. An age of zero means no age test; otherwise the age is exclusive.</summary>
public sealed record RuleDefinition(CleanMode Mode, RuleMatchKind Kind, string Category, string Target,
    int MinAgeHoursExclusive, int MaxDepth);

/// <summary>An immutable manual detection rule, separate from runtime candidate eligibility.</summary>
public sealed class DetectionRule
{
    public const int MaxCategoryLength = 40;
    public const int MaxPatternLength = 128;
    public const int MaxAgeHours = 87_600;
    public const int MaxSearchDepth = ScanPath.MaxDepth;

    private readonly ScanRule? factoryRule;

    private DetectionRule(string id, RuleDefinition definition, bool enabled, RuleScope scope, ScanRule? factoryRule)
    {
        Id = id;
        Definition = definition;
        Enabled = enabled;
        Scope = scope;
        this.factoryRule = factoryRule;
    }

    public string Id { get; }
    public RuleDefinition Definition { get; }
    public bool Enabled { get; }
    public RuleScope Scope { get; }
    public bool IsFactory => factoryRule is not null;

    /// <summary>
    /// The original runtime rule for dispatch to independent factory verification, if enabled and
    /// unmodified. Neither this reference nor a preview match is evidence of eligibility.
    /// </summary>
    public ScanRule? FactoryRuleForVerification => Enabled ? factoryRule : null;

    public static DetectionRule Create(RuleDefinition definition) =>
        FromCustom(Guid.NewGuid().ToString("D"), definition, enabled: true);

    public DetectionRule Edit(RuleDefinition definition)
    {
        var validated = Validate(definition);
        if (validated == Definition)
            return this;

        return new(IsFactory ? Guid.NewGuid().ToString("D") : Id, validated, Enabled, RuleScope.SelectedRoots, null);
    }

    public DetectionRule Duplicate() =>
        new(Guid.NewGuid().ToString("D"), Definition, Enabled, RuleScope.SelectedRoots, null);

    public DetectionRule WithEnabled(bool enabled) =>
        enabled == Enabled ? this : new(Id, Definition, enabled, Scope, factoryRule);

    internal static DetectionRule FromCustom(string id, RuleDefinition definition, bool enabled)
    {
        if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != id)
            throw new ArgumentException("Expected a nonempty canonical custom rule ID.", nameof(id));
        return new(id, Validate(definition), enabled, RuleScope.SelectedRoots, null);
    }

    internal static DetectionRule FromFactory(ScanCatalog catalog, CleanMode mode)
    {
        var rule = catalog.For(mode);
        if (mode == CleanMode.General)
            return new(rule.Id,
                new(mode, RuleMatchKind.FileNamePattern, rule.Category, "*" + ScanPolicy.TemporaryExtension,
                    (int)catalog.MinimumTempAge.TotalHours, MaxSearchDepth),
                true, RuleScope.CurrentUserLocalTemp, rule);
        return new(rule.Id, new(mode, RuleMatchKind.DirectoryName, rule.Category, catalog.IntermediateDirectory,
            0, MaxSearchDepth), true, RuleScope.DirectParentProjectMarker, rule);
    }

    private static RuleDefinition Validate(RuleDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!Enum.IsDefined(definition.Mode))
            throw new ArgumentException("Select a supported search mode.", nameof(RuleDefinition.Mode));
        if (definition.Category is not { Length: > 0 and <= MaxCategoryLength } category
            || !char.IsAsciiLetterOrDigit(category[0])
            || category.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-')))
            throw new ArgumentException("Use an ASCII category identifier starting with a letter or digit.",
                nameof(RuleDefinition.Category));
        if (definition.MinAgeHoursExclusive is < 0 or > MaxAgeHours)
            throw new ArgumentException("Minimum age is out of range.", nameof(RuleDefinition.MinAgeHoursExclusive));
        if (definition.MaxDepth is < 0 or > MaxSearchDepth)
            throw new ArgumentException("Maximum depth is out of range.", nameof(RuleDefinition.MaxDepth));

        switch (definition.Kind)
        {
            case RuleMatchKind.DirectoryRoot when ScanPath.TryParse(definition.Target, allowVolume: false, out var root):
                return definition with { Target = root.Value };
            case RuleMatchKind.DirectoryName when definition.Target is { } name && ScanPath.ValidName(name):
            case RuleMatchKind.FileNamePattern when ValidPattern(definition.Target):
                return definition;
            case RuleMatchKind.DirectoryRoot or RuleMatchKind.DirectoryName or RuleMatchKind.FileNamePattern:
                throw new ArgumentException("Enter a safe local folder path, directory name, or bounded filename pattern as applicable.",
                    nameof(RuleDefinition.Target));
            default:
                throw new ArgumentException("Select a supported match kind.", nameof(RuleDefinition.Kind));
        }
    }

    private static bool ValidPattern(string? pattern)
    {
        if (pattern is not { Length: > 0 and <= MaxPatternLength } || pattern == "*")
            return false;
        var star = pattern.IndexOf('*');
        return star < 0 ? ScanPath.ValidName(pattern)
            : star == pattern.LastIndexOf('*') && ScanPath.ValidName(pattern.Replace('*', '_'));
    }

    internal static bool MatchesNamePattern(string pattern, string name)
    {
        var star = pattern.IndexOf('*');
        if (star < 0)
            return pattern.Equals(name, StringComparison.OrdinalIgnoreCase);
        return name.Length >= pattern.Length - 1
            && name.AsSpan().StartsWith(pattern.AsSpan(0, star), StringComparison.OrdinalIgnoreCase)
            && name.AsSpan().EndsWith(pattern.AsSpan(star + 1), StringComparison.OrdinalIgnoreCase);
    }
}

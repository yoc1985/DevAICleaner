using System.Collections.Immutable;

namespace DevAICleaner.Core.RuleEditing;

public enum RulePreview { NoMatch, Match, InvalidSample, Protected }

/// <summary>
/// Caller-supplied preview metadata, not trusted evidence. Depth is measured from SearchRoot
/// (root = 0, immediate child = 1). Preview neither opens files nor checks on-disk protections.
/// </summary>
public sealed record RuleSample(CleanMode Mode, string SearchRoot, string Path, bool IsDirectory,
    DateTimeOffset? LastWriteUtc, DateTimeOffset Now, string? CurrentUserTempRoot = null,
    bool HasDirectParentProjectMarker = false);

public sealed class DetectionCatalog
{
    public const int CurrentSchemaVersion = 2;
    public const int MaxRules = 128;
    public const int MaxProtectedPaths = ScanSettings.MaxProtectedPaths;

    private static readonly Lazy<DetectionCatalog> DefaultCatalog = new(() => FromLegacy(ScanSettings.Default));

    private DetectionCatalog(ImmutableArray<DetectionRule> rules, ScanSettings inheritedRestrictions,
        ImmutableArray<string> additionalProtectedPaths)
    {
        Rules = rules;
        InheritedRestrictions = inheritedRestrictions;
        AdditionalProtectedPaths = additionalProtectedPaths;
        var paths = inheritedRestrictions.ProtectedPaths.Concat(additionalProtectedPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length > MaxProtectedPaths)
            throw new ArgumentException("Too many effective protected paths.", nameof(additionalProtectedPaths));
        LegacyRestrictions = ScanSettings.FromRestrictions(inheritedRestrictions.DisabledRuleIds.ToArray(), paths);
        ManualProtections = ScanSettings.FromRestrictions([], paths);
    }

    public static DetectionCatalog Factory => DefaultCatalog.Value;
    public int SchemaVersion => CurrentSchemaVersion;
    public ImmutableArray<DetectionRule> Rules { get; }
    public ImmutableArray<string> AdditionalProtectedPaths { get; }

    /// <summary>Only restrictions for existing runtime rules; no editor rule can flow to MCP.</summary>
    public ScanSettings LegacyRestrictions { get; }

    /// <summary>Personal paths for intersection with the manual scanner's mandatory protections.</summary>
    public ScanSettings ManualProtections { get; }

    internal ScanSettings InheritedRestrictions { get; }

    public ImmutableArray<DetectionRule> ForMode(CleanMode mode) =>
        [.. Rules.Where(rule => rule.Enabled && rule.Definition.Mode == mode)];

    public DetectionCatalog WithRules(IEnumerable<DetectionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var copy = rules.Take(MaxRules + 1).ToImmutableArray();
        if (copy.Length > MaxRules)
            throw new ArgumentException("Too many rules.", nameof(rules));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in copy)
        {
            if (rule is null || !ids.Add(rule.Id))
                throw new ArgumentException("Expected distinct non-null rules.", nameof(rules));
            if (IsProtectedRoot(rule, ManualProtections.ProtectedPaths))
                throw new ArgumentException("An enabled folder rule cannot target a protected path.", nameof(RuleDefinition.Target));
        }
        return new(copy, InheritedRestrictions, AdditionalProtectedPaths);
    }

    public DetectionCatalog WithAdditionalProtectedPaths(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var copy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Take(MaxProtectedPaths + 1))
        {
            if (!ScanPath.TryParse(path, allowVolume: true, out var parsed) || !copy.Add(parsed.Value))
                throw new ArgumentException("Invalid or duplicate protected path.", nameof(paths));
        }
        return new DetectionCatalog(Rules, InheritedRestrictions, [.. copy]).DisableProtectedRoots();
    }

    public DetectionCatalog RestoreFactory() => new(Factory.Rules, InheritedRestrictions, AdditionalProtectedPaths);

    public RulePreview Preview(string ruleId, RuleSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (!Enum.IsDefined(sample.Mode)
            || !ScanPath.TryParse(sample.SearchRoot, allowVolume: true, out var root)
            || !ScanPath.TryParse(sample.Path, allowVolume: sample.IsDirectory, out var candidate)
            || !Contains(root.Value, candidate.Value)
            || !sample.IsDirectory && root.Parts.Length == candidate.Parts.Length)
            return RulePreview.InvalidSample;

        if (ManualProtections.ProtectedPaths.Any(path => Contains(path, candidate.Value)))
            return RulePreview.Protected;

        var rule = Rules.FirstOrDefault(entry => entry.Id == ruleId);
        if (rule is null || !rule.Enabled || rule.Definition.Mode != sample.Mode
            || candidate.Parts.Length - root.Parts.Length > rule.Definition.MaxDepth)
            return RulePreview.NoMatch;

        var definition = rule.Definition;
        if (definition.MinAgeHoursExclusive > 0
            && (sample.LastWriteUtc is not { } lastWrite
                || sample.Now - lastWrite <= TimeSpan.FromHours(definition.MinAgeHoursExclusive)))
            return RulePreview.NoMatch;

        var name = candidate.Parts.LastOrDefault() ?? "";
        if (rule.Scope == RuleScope.CurrentUserLocalTemp
            && (sample.IsDirectory || !ScanPath.TryParse(sample.CurrentUserTempRoot, allowVolume: false, out var temp)
                || !Contains(temp.Value, candidate.Value) || temp.Parts.Length == candidate.Parts.Length
                || name.Length == ScanPolicy.TemporaryExtension.Length))
            return RulePreview.NoMatch;
        if (rule.Scope == RuleScope.DirectParentProjectMarker
            && (!sample.HasDirectParentProjectMarker || root.Parts.Length == candidate.Parts.Length))
            return RulePreview.NoMatch;

        var matches = definition.Kind switch
        {
            RuleMatchKind.DirectoryName => sample.IsDirectory && definition.Target.Equals(name, StringComparison.OrdinalIgnoreCase),
            RuleMatchKind.DirectoryRoot => Contains(definition.Target, candidate.Value)
                && (sample.IsDirectory || !definition.Target.Equals(candidate.Value, StringComparison.OrdinalIgnoreCase)),
            RuleMatchKind.FileNamePattern => !sample.IsDirectory && DetectionRule.MatchesNamePattern(definition.Target, name),
            _ => false
        };
        return matches ? RulePreview.Match : RulePreview.NoMatch;
    }

    internal static DetectionCatalog FromLegacy(ScanSettings legacy)
    {
        var factory = ScanCatalog.Factory;
        return new([.. Enum.GetValues<CleanMode>().Select(mode => DetectionRule.FromFactory(factory, mode))
            .Select(rule => rule.WithEnabled(!legacy.DisabledRuleIds.Contains(rule.Id)))], legacy, []);
    }

    internal static DetectionCatalog FromStored(DetectionRule[] rules, ScanSettings inherited, ScanSettings currentLegacy,
        string[] additionalPaths)
    {
        var newDisables = currentLegacy.DisabledRuleIds.Except(inherited.DisabledRuleIds, StringComparer.Ordinal);
        var effectiveRules = rules.Select(rule => rule.IsFactory && newDisables.Contains(rule.Id)
            ? rule.WithEnabled(false) : rule);
        var restrictions = ScanSettings.FromRestrictions(
            [.. inherited.DisabledRuleIds.Union(currentLegacy.DisabledRuleIds, StringComparer.Ordinal)],
            [.. inherited.ProtectedPaths.Union(currentLegacy.ProtectedPaths, StringComparer.OrdinalIgnoreCase)]);
        // Check the rules against the stored protections first. New exclusions may legitimately
        // cover an existing rule; they still take precedence over every preview and runtime match.
        var stored = new DetectionCatalog([], inherited, []).WithAdditionalProtectedPaths(additionalPaths).WithRules(rules);
        return new DetectionCatalog([.. effectiveRules], restrictions, stored.AdditionalProtectedPaths).DisableProtectedRoots();
    }

    private DetectionCatalog DisableProtectedRoots() =>
        new([.. Rules.Select(rule => IsProtectedRoot(rule, ManualProtections.ProtectedPaths) ? rule.WithEnabled(false) : rule)],
            InheritedRestrictions, AdditionalProtectedPaths);

    private static bool IsProtectedRoot(DetectionRule rule, ImmutableArray<string> protections) =>
        rule.Enabled && rule.Definition.Kind == RuleMatchKind.DirectoryRoot
        && protections.Any(path => Contains(path, rule.Definition.Target));

    private static bool Contains(string root, string path) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
        && (path.Length == root.Length || root[^1] == '\\' || path[root.Length] == '\\');
}

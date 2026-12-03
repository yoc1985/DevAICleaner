using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

internal sealed partial class ScanOperation
{
    private bool MayMatchCustom(int depth, bool directory) => customRules.Any(rule =>
        depth <= rule.Definition.MaxDepth && (directory
            ? rule.Definition.Kind != RuleMatchKind.FileNamePattern
            : rule.Definition.Kind != RuleMatchKind.DirectoryName));

    private void ConsiderCustom(WindowsNode node, int depth, LocalGitIndex? git)
    {
        if (customRules.IsEmpty || published.Contains(node.Identity))
            return;
        foreach (var custom in customRules)
        {
            Checkpoint();
            var rule = custom.Definition;
            if (depth > rule.MaxDepth || rule.MinAgeHoursExclusive > 0 &&
                clock.GetUtcNow() - node.Initial.LastWriteUtc <= TimeSpan.FromHours(rule.MinAgeHoursExclusive))
                continue;
            var match = rule.Kind switch
            {
                RuleMatchKind.DirectoryRoot => node.FullPath.Equals(rule.Target, StringComparison.OrdinalIgnoreCase)
                    ? node.Directory
                    : node.FullPath.Length > rule.Target.Length && node.FullPath[rule.Target.Length] == '\\'
                      && node.FullPath.StartsWith(rule.Target, StringComparison.OrdinalIgnoreCase),
                RuleMatchKind.DirectoryName => node.Directory && node.Name.Equals(rule.Target, StringComparison.OrdinalIgnoreCase),
                RuleMatchKind.FileNamePattern => !node.Directory && DetectionRule.MatchesNamePattern(rule.Target, node.Name),
                _ => false
            };
            if (!match)
                continue;

            if (!node.Directory && (node.Initial.Links != 1 ||
                (node.Initial.Attributes & WindowsNode.UnsafeFileAttributes) != 0))
            {
                Record(SkipReason.UnsafeFile);
                return;
            }
            if (git?.Tracks(node) == true)
            {
                Record(SkipReason.TrackedByGit);
                return;
            }
            // A stable root repository index and absence of newly created nested repositories
            // are mandatory even though this result has no action authority.
            for (var directory = node.Directory ? node : node.Parent; directory is not null; directory = directory.Parent)
                if (!ReferenceEquals(directory, git?.Root) && HasUnexpectedGit(directory))
                    return;
            git?.Guard();
            VerifyObservation(node);
            Publish(node, CandidateKind.InspectionOnly, SnapshotOf(node, custom.Id), SkipReason.CustomRuleInspection,
                new ScanRule(custom.Id, rule.Category));
            return;
        }
    }
}

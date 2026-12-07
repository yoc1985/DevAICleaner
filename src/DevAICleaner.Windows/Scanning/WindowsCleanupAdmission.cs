using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Windows.Scanning;

public sealed partial class WindowsScanner
{
    private ManualObservation? manualObservation;

    // At most the latest public manual scan is authoritative as an observation. Neither a
    // preview, a revalidation nor a scan that timed out can publish candidates for cleanup.
    private sealed class ManualObservation(PreparedManualScan plan, SavedManualSource? savedSource)
    {
        internal PreparedManualScan Plan { get; } = plan;
        internal SavedManualSource? SavedSource { get; } = savedSource;
        internal ScanResult? Result { get; set; }
    }

    private sealed record CleanupPolicyEvidence(CatalogSnapshot? Catalog);

    private static CleanupPolicyEvidence? ObserveCleanupPolicy(ScanEnvironment environment, Action checkpoint)
    {
        try { return new(ReadCleanupCatalog(environment.ResolveHost(), checkpoint)); }
        catch (ScanPolicyException) { return null; } // Inspection still works; cleanup must refuse.
    }

    private ManualObservation BeginManualObservation(PreparedManualScan plan, SavedManualSource? savedSource)
    {
        lock (ownerLock)
            return manualObservation = new(plan, savedSource);
    }

    private void PublishManualObservation(ManualObservation observation, ScanResult result, CancellationToken token)
    {
        lock (ownerLock)
            if (ReferenceEquals(observation, manualObservation) && !token.IsCancellationRequested &&
                observation.Plan.Request.Scope == ManualScopeKind.Folders && result.Status == ScanStatus.Complete)
                observation.Result = result;
    }

    private (EffectiveScanPolicy Policy, CatalogSnapshot? Catalog) ReloadPermanentPolicy(PreparedManualScan plan,
        Action checkpoint)
    {
        checkpoint();
        if (!OperatingSystem.IsWindows())
            throw new ScanPolicyException(SkipReason.UnsupportedVolume);
        var host = new ScanEnvironment(context, checkpoint, scoped: true).ResolveHost();
        var current = ReadCleanupCatalog(host, checkpoint);
        var restrictions = plan.Request.Settings ?? ScanSettings.Default;
        if (current is not null)
            restrictions = IntersectManualRestrictions(restrictions, current.Catalog);
        return (new ScanEnvironment(host, checkpoint, scoped: true).LoadPolicy(restrictions), current);
    }

    private static CatalogSnapshot? ReadCleanupCatalog(ScanProtectionContext host, Action checkpoint)
    {
        if (host.SettingsFile is not { } path)
            return null;
        var directory = Path.GetDirectoryName(path.Value)!;
        CatalogSnapshot? snapshot;
        try { snapshot = new DetectionCatalogStore(directory).Open().Snapshot; }
        catch (ArgumentException) { throw new ScanPolicyException(SkipReason.SettingsUnavailable); }
        checkpoint();
        return snapshot ?? throw new ScanPolicyException(SkipReason.SettingsUnavailable);
    }

    private static bool SameCleanupRevision(CatalogSnapshot? left, CatalogSnapshot? right) =>
        left is null ? right is null : left.IsSameRevision(right);

    private static ScanSettings IntersectManualRestrictions(ScanSettings session, DetectionCatalog catalog) =>
        ScanSettings.FromRestrictions(
            [.. session.DisabledRuleIds.Union(catalog.LegacyRestrictions.DisabledRuleIds, StringComparer.Ordinal)],
            [.. session.ProtectedPaths.Union(catalog.ManualProtections.ProtectedPaths, StringComparer.OrdinalIgnoreCase)]);

    private static bool SameDetectionPolicy(DetectionCatalog before, DetectionCatalog after) =>
        before.LegacyRestrictions.DisabledRuleIds.ToHashSet(StringComparer.Ordinal)
            .SetEquals(after.LegacyRestrictions.DisabledRuleIds) &&
        before.ManualProtections.ProtectedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(after.ManualProtections.ProtectedPaths) &&
        before.Rules.Select(Rule).SequenceEqual(after.Rules.Select(Rule));

    private static (string Id, bool IsFactory, bool Enabled, RuleScope Scope, RuleDefinition Definition) Rule(DetectionRule rule) =>
        (rule.Id, rule.IsFactory, rule.Enabled, rule.Scope, rule.Definition);
}

internal sealed partial class ScanOperation
{
    // The scan and the action share the factory eligibility and snapshot format.
    internal static SkipReason? TemporaryFileOmission(WindowsNode node, TimeProvider clock, ScanCatalog catalog)
    {
        var stamp = node.Initial;
        if (node.Directory || stamp.Links != 1 || (stamp.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
            return SkipReason.UnsafeFile;
        return ScanPolicy.TemporaryFile(node.Name, stamp.LastWriteUtc, clock.GetUtcNow(), catalog);
    }

    internal static string TemporarySnapshotOf(WindowsNode node, ScanCatalog catalog) => BuildDigest(writer =>
    {
        writer.Write(catalog.Version);
        writer.Write(catalog.General.Id);
        writer.Write(node.FullPath);
        for (WindowsNode? part = node; part is not null; part = part.Parent)
        {
            writer.Write(part.Name);
            WriteIdentity(writer, part.Identity);
        }
        WriteStamp(writer, node.Initial);
        writer.Write("");
    });
}

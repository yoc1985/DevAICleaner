using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.ApprovedRoots;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Windows.ApprovedRoots
{
    // One short-lived environment per operation; no traversal or scanner slot acquisition.
    internal sealed class ApprovedRootValidation(ScanEnvironment environment, ProtectionPolicy policy,
        ScanPath settings, string tempPath, Action checkpoint)
    {
        internal string TempPath => tempPath;

        internal static ApprovedRootValidation? TryCreate(ScanProtectionContext? context, string settingsDirectory,
            ScanSettings session, Action checkpoint)
        {
            try
            {
                checkpoint();
                var environment = new ScanEnvironment(context, checkpoint, scoped: true);
                var host = environment.ResolveHost();
                var catalog = new DetectionCatalogStore(settingsDirectory).Open().Snapshot;
                if (catalog is null || !ScanPath.TryParse(settingsDirectory, false, out var settings))
                    return null;
                var restrictions = WindowsScanner.ApprovedRootRestrictions(session, catalog.Catalog);
                var current = environment.LoadPolicy(restrictions);
                return new(environment, current.Protection, settings, host.TempRoot.Value, checkpoint);
            }
            catch (Exception ex) when (ex is ScanPolicyException or JsonException ||
                ApprovedRootRegistry.IsUnavailable(ex) && ex is not TimeoutException)
            {
                return null;
            }
        }

        internal NodeChain? OpenFolder(string input, CleanMode mode)
        {
            checkpoint();
            if (!ApprovedRootJson.TryCanonical(input, out var path))
                return null;
            NodeChain? chain = null;
            try
            {
                chain = ManualRootAnchor.Open(environment, policy, path, mode, checkpoint);
                var anchor = ManualRootAnchor.Capture(chain.Leaf, checkpoint);
                // The picker is not a normalizer. Do not silently substitute an alias or
                // case variant. A verified Temp path (and its subtree) is not a saved source.
                var settingsPath = new PhysicalPath(Native.ResolveVolume(settings.Drive), settings.Parts);
                if (!anchor.Path.Value.Equals(path.Value, StringComparison.Ordinal) ||
                    settingsPath.Contains(anchor.Physical) ||
                    mode == CleanMode.AiDev && policy.TempRoot.Contains(anchor.Physical))
                    return null;
                var verified = chain;
                chain = null;
                return verified;
            }
            catch (Exception ex) when (ApprovedRootRegistry.IsUnavailable(ex) && ex is not TimeoutException)
            {
                return null;
            }
            finally { chain?.Dispose(); }
        }

        internal bool Matches(ApprovedRoot entry)
        {
            using var chain = OpenMatching(entry);
            return chain is not null;
        }

        internal NodeChain? OpenMatching(ApprovedRoot entry)
        {
            var chain = OpenFolder(entry.Path, CleanMode.AiDev);
            if (chain is not null && chain.Leaf.Identity == entry.Identity && chain.Leaf.Initial.Created == entry.Created)
                return chain;
            chain?.Dispose();
            return null;
        }
    }
}

namespace DevAICleaner.Windows.Scanning
{
    public sealed partial class WindowsScanner
    {
        internal static ScanSettings ApprovedRootRestrictions(ScanSettings session,
            Core.RuleEditing.DetectionCatalog catalog) => IntersectManualRestrictions(session, catalog);

        /// <summary>Checks that normal scope review froze the same object, not simply the same path.</summary>
        public bool IsApprovedRootPlan(ManualScanPlan? plan, ApprovedRootSelection selection) =>
            plan is PreparedManualScan { Request: { Scope: ManualScopeKind.Folders, Mode: CleanMode.AiDev } } source
            && ReferenceEquals(source.Owner, this) && source.Roots.Length == 1
            && source.Roots[0].Target is { } anchor && anchor.Path.Value == selection.Path
            && anchor.Identity == selection.Entry.Identity && anchor.Created == selection.Entry.Created;
    }
}

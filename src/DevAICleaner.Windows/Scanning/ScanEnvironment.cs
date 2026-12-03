using System.Collections.Immutable;
using System.Security;
using System.Text.Json;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal sealed class ScanPolicyException(SkipReason reason, SkipReason? detail = null) : Exception
{
    internal SkipReason Reason { get; } = reason;
    internal SkipReason? Detail { get; } = detail;
}

internal sealed record EffectiveScanPolicy(ScanCatalog Catalog, ImmutableHashSet<string> DisabledRules,
    ProtectionPolicy Protection)
{
    internal bool IsDisabled(CleanMode mode) => DisabledRules.Contains(Catalog.For(mode).Id);

    internal bool SameAs(EffectiveScanPolicy other) =>
        Catalog.Version == other.Catalog.Version &&
        SameRule(Catalog.Development, other.Catalog.Development) && SameRule(Catalog.General, other.Catalog.General) &&
        Catalog.MinimumTempAge == other.Catalog.MinimumTempAge &&
        Catalog.IntermediateDirectory == other.Catalog.IntermediateDirectory &&
        Catalog.ProjectMarkerExtensions.SequenceEqual(other.Catalog.ProjectMarkerExtensions, StringComparer.Ordinal) &&
        DisabledRules.SetEquals(other.DisabledRules) && Protection.SameAs(other.Protection);

    internal static bool SameRule(ScanRule left, ScanRule right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.Category, right.Category, StringComparison.Ordinal) &&
        left.Risk == right.Risk;
}

// Short-lived per observation. Do not reuse the volume cache across separate policy/identity checks.
internal sealed class ScanEnvironment(ScanProtectionContext? context, Action checkpoint, bool scoped = false)
{
    private readonly Dictionary<string, Guid> volumes = new(StringComparer.OrdinalIgnoreCase);

    internal EffectiveScanPolicy LoadPolicy(ScanSettings? suppliedSettings, CleanMode? manualMode = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new ScanPolicyException(SkipReason.UnsupportedVolume);

        ScanCatalog catalog;
        try { catalog = ScanCatalog.Factory; }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new ScanPolicyException(SkipReason.CatalogUnavailable);
        }

        var host = ResolveHost();

        ScopedCheckpoint();
        ScanSettings stored;
        try { stored = LoadSettings(host.SettingsFile); }
        catch (Exception ex) when (ex is ScanIoException or JsonException)
        {
            throw new ScanPolicyException(SkipReason.SettingsUnavailable, IoReason(ex));
        }

        var supplied = suppliedSettings ?? ScanSettings.Default;
        var disabled = stored.DisabledRuleIds.Concat(supplied.DisabledRuleIds).ToImmutableHashSet(StringComparer.Ordinal);
        // Preserve the manual read's refusal precedence before resolving additional protections.
        if (manualMode is { } mode && disabled.Contains(catalog.For(mode).Id))
            throw new ScanPolicyException(SkipReason.RuleDisabled);
        ScopedCheckpoint();
        try
        {
            return new(catalog, disabled,
                new ProtectionPolicy(host, stored.ProtectedPaths.Concat(supplied.ProtectedPaths), ResolveVolume, checkpoint));
        }
        catch (ScanIoException ex)
        {
            throw new ScanPolicyException(SkipReason.ProtectionUnavailable, ex.Reason);
        }
    }

    internal ScanProtectionContext ResolveHost()
    {
        ScopedCheckpoint();
        try { return context ?? ScanProtectionContext.Resolve(checkpoint); }
        catch (Exception ex) when (ex is ScanIoException or ArgumentException or IOException
            or UnauthorizedAccessException or SecurityException)
        {
            throw new ScanPolicyException(SkipReason.ProtectionUnavailable, IoReason(ex));
        }
    }

    internal NodeChain OpenRoot(ScanPath path, ProtectionPolicy protection, ImmutableArray<CleanMode> modes,
        FileIdentity? expectedVolumeRoot = null)
    {
        var volume = ResolveVolume(path.Drive);
        if (expectedVolumeRoot is { } expected && volume != expected.VolumeId)
            throw new ScanIoException(SkipReason.ObjectChanged);
        foreach (var mode in modes)
            if (protection.CheckRoot(new(volume, path.Parts), mode) is { } rejected)
                throw new ScanIoException(rejected);

        var chain = NodeChain.Open(path, volume, checkpoint, expectedVolumeRoot);
        try
        {
            var root = chain.Leaf;
            if (!root.Directory)
                throw new ScanIoException(SkipReason.InvalidRoot);
            foreach (var mode in modes)
            {
                if (chain.Nodes.Any(node => protection.IsHiddenScanComponent(node, mode)))
                    throw new ScanIoException(SkipReason.UnsafeFile);
                if (protection.CheckRoot(PhysicalPath.Of(root), mode) is { } rejected)
                    throw new ScanIoException(rejected);
            }
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    private ScanSettings LoadSettings(ScanPath? path)
    {
        if (path is not { } settings)
            return ScanSettings.Default;
        try
        {
            using var file = NodeChain.Open(settings, ResolveVolume(settings.Drive), checkpoint);
            ScopedCheckpoint();
            var raw = file.Leaf.ReadStableBytes(65_536, checkpoint);
            var json = raw.AsSpan();
            if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                json = json[3..];
            return ScanSettings.Parse(json);
        }
        catch (ScanIoException ex) when (ex.NotFound)
        {
            return ScanSettings.Default;
        }
    }

    private Guid ResolveVolume(string drive)
    {
        checkpoint();
        if (!volumes.TryGetValue(drive, out var volume))
            volumes.Add(drive, volume = Native.ResolveVolume(drive));
        return volume;
    }

    private void ScopedCheckpoint()
    {
        if (scoped)
            checkpoint();
    }

    private static SkipReason? IoReason(Exception exception) => exception switch
    {
        ScanIoException io => io.Reason,
        UnauthorizedAccessException or SecurityException => SkipReason.AccessDenied,
        IOException => SkipReason.ObjectUnavailable,
        _ => null
    };
}

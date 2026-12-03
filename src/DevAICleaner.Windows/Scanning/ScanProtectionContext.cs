using System.Collections.Immutable;
using DevAICleaner.Core;
using Microsoft.Win32;

namespace DevAICleaner.Windows.Scanning;

/// <summary>Trusted host configuration for isolated scans, not user settings or an authorization grant.</summary>
public sealed class ScanProtectionContext
{
    public ScanProtectionContext(string localUserTempRoot, IEnumerable<string> protectedPaths, string? settingsFilePath = null)
        : this(localUserTempRoot, protectedPaths, settingsFilePath, [])
    {
    }

    private ScanProtectionContext(string localUserTempRoot, IEnumerable<string> protectedPaths, string? settingsFilePath,
        ImmutableArray<string> tempAncestorExceptions)
    {
        ArgumentNullException.ThrowIfNull(protectedPaths);
        TempRoot = Parse(localUserTempRoot);
        SettingsFile = settingsFilePath is null ? null : Parse(settingsFilePath);
        var paths = protectedPaths.Take(257).ToArray();
        if (paths.Length > 256)
            throw new ArgumentException("At most 256 context protections are supported.", nameof(protectedPaths));
        Protected = [.. paths.Select(path => Parse(path, allowVolume: true))];
        TempAncestorExceptions = [.. tempAncestorExceptions.Select(path => Parse(path))];
    }

    internal ScanPath TempRoot { get; }
    internal ScanPath? SettingsFile { get; }
    internal ImmutableArray<ScanPath> Protected { get; }
    internal ImmutableArray<ScanPath> TempAncestorExceptions { get; }

    internal static ScanProtectionContext Resolve(Action checkpoint)
    {
        static string Folder(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

        var local = Folder(Environment.SpecialFolder.LocalApplicationData);
        var home = Folder(Environment.SpecialFolder.UserProfile);
        var profiles = Native.ProfilesDirectory();
        var windows = Folder(Environment.SpecialFolder.Windows);
        var app = WindowsNode.Join(Parse(local).Value, "DevAICleaner");

        return new ScanProtectionContext(WindowsNode.Join(local, "Temp"),
            [
                windows, Folder(Environment.SpecialFolder.System),
                Folder(Environment.SpecialFolder.ProgramFiles), Folder(Environment.SpecialFolder.ProgramFilesX86),
                Folder(Environment.SpecialFolder.CommonProgramFiles), Folder(Environment.SpecialFolder.CommonProgramFilesX86),
                Folder(Environment.SpecialFolder.CommonApplicationData), Folder(Environment.SpecialFolder.ApplicationData),
                app, AppContext.BaseDirectory,
                .. RegisteredProfilePaths(windows, profiles, home, checkpoint)
            ],
            WindowsNode.Join(app, "settings.json"), [profiles, home, local]);
    }

    private static ImmutableArray<string> RegisteredProfilePaths(string windows, string profileContainer,
        string currentProfile, Action checkpoint)
    {
        var system = Parse(windows);
        var container = Parse(profileContainer);
        var current = Parse(currentProfile);
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var profileList = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList",
            writable: false) ?? throw new ScanIoException(SkipReason.ProtectionUnavailable);
        if (profileList.SubKeyCount > 128)
            throw new ScanIoException(SkipReason.ProtectionUnavailable);
        var names = profileList.GetSubKeyNames();
        if (names.Length > 128)
            throw new ScanIoException(SkipReason.ProtectionUnavailable);

        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var name in names)
        {
            checkpoint();
            using var entry = profileList.OpenSubKey(name, writable: false);
            if (entry?.GetValue("ProfileImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not string path)
                throw new ScanIoException(SkipReason.ProtectionUnavailable);

            path = path.Replace("%SystemDrive%", system.Drive[..2], StringComparison.OrdinalIgnoreCase)
                .Replace("%SystemRoot%", system.Value, StringComparison.OrdinalIgnoreCase);
            if (path.Contains('%'))
                throw new ScanIoException(SkipReason.ProtectionUnavailable);
            var parsed = Parse(path);
            // These already have a protected parent; the current profile's exact Temp exception
            // must not be added as a second unconditional protection.
            if (!parsed.Value.Equals(current.Value, StringComparison.OrdinalIgnoreCase)
                && !CoveredBy(container, parsed) && !CoveredBy(system, parsed))
                paths.Add(parsed.Value);
        }
        return paths.ToImmutable();

        static bool CoveredBy(ScanPath ancestor, ScanPath path) =>
            ancestor.Drive == path.Drive && ancestor.Parts.Length <= path.Parts.Length
            && ancestor.Parts.SequenceEqual(path.Parts.Take(ancestor.Parts.Length), StringComparer.OrdinalIgnoreCase);
    }

    private static ScanPath Parse(string? path, bool allowVolume = false) =>
        ScanPath.TryParse(path, allowVolume, out var parsed) ? parsed
            : throw new ArgumentException("An unambiguous absolute local path is required.");
}

internal sealed class NodeChain : IDisposable
{
    private readonly List<WindowsNode> nodes = [];
    internal WindowsNode Leaf => nodes[^1];
    internal IReadOnlyList<WindowsNode> Nodes => nodes;

    // Transfer only the selected directory's handle. Ancestors are still closed by Dispose.
    internal WindowsNode RetainLeaf()
    {
        var leaf = Leaf;
        nodes.RemoveAt(nodes.Count - 1);
        return leaf;
    }

    internal static NodeChain Open(ScanPath path, Guid volume, Action checkpoint, FileIdentity? expectedVolumeRoot = null)
    {
        var chain = new NodeChain();
        try
        {
            checkpoint();
            chain.nodes.Add(WindowsNode.OpenVolume(path.Drive, volume));
            if (expectedVolumeRoot is { } expected && chain.Leaf.Identity != expected)
                throw new ScanIoException(SkipReason.ObjectChanged);
            foreach (var name in path.Parts)
            {
                checkpoint();
                chain.nodes.Add(chain.Leaf.Open(name));
            }
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    internal static PhysicalPath BindProtection(ScanPath path, Guid volume, Action checkpoint)
    {
        using var chain = new NodeChain();
        checkpoint();
        chain.nodes.Add(WindowsNode.OpenVolume(path.Drive, volume, metadataOnly: true));
        foreach (var name in path.Parts)
        {
            checkpoint();
            try
            {
                chain.nodes.Add(chain.Leaf.Open(name));
            }
            catch (ScanIoException ex) when (ex.NotFound)
            {
                // Keep the intended name for a not-yet-created protection. Existing components
                // were resolved, so an 8.3 alias or reparse cannot silently weaken the policy.
                break;
            }
        }
        var bound = chain.nodes.Skip(1).Select(n => n.Name);
        return new(volume, [.. bound, .. path.Parts.Skip(chain.nodes.Count - 1)]);
    }

    public void Dispose()
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
            nodes[i].Dispose();
    }
}

internal readonly record struct PhysicalPath(Guid Volume, string[] Parts)
{
    internal static PhysicalPath Of(WindowsNode node) =>
        new(node.Identity.VolumeId, node.Parent is null ? [] : node.FullPath[3..].Split('\\'));

    internal bool Contains(PhysicalPath other) =>
        Volume == other.Volume && Parts.Length <= other.Parts.Length &&
        Parts.SequenceEqual(other.Parts.Take(Parts.Length), StringComparer.OrdinalIgnoreCase);

    internal static IEqualityComparer<PhysicalPath> Comparer { get; } = new ComponentComparer();

    private sealed class ComponentComparer : IEqualityComparer<PhysicalPath>
    {
        public bool Equals(PhysicalPath left, PhysicalPath right) =>
            left.Parts.Length == right.Parts.Length && left.Contains(right);

        public int GetHashCode(PhysicalPath path)
        {
            var hash = new HashCode();
            hash.Add(path.Volume);
            foreach (var part in path.Parts)
                hash.Add(part, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }
}

internal sealed class ProtectionPolicy
{
    private readonly PhysicalPath tempRoot;
    private readonly ImmutableArray<PhysicalPath> protectedPaths;
    private readonly ImmutableArray<PhysicalPath> tempAncestorExceptions;

    internal PhysicalPath TempRoot => tempRoot;

    internal bool SameAs(ProtectionPolicy other) =>
        PhysicalPath.Comparer.Equals(tempRoot, other.tempRoot) &&
        protectedPaths.ToHashSet(PhysicalPath.Comparer).SetEquals(other.protectedPaths) &&
        tempAncestorExceptions.ToHashSet(PhysicalPath.Comparer).SetEquals(other.tempAncestorExceptions);

    internal ProtectionPolicy(ScanProtectionContext context, IEnumerable<string> additional,
        Func<string, Guid> volume, Action checkpoint)
    {
        var bindings = new Dictionary<string, PhysicalPath>(StringComparer.OrdinalIgnoreCase);
        PhysicalPath Physical(ScanPath path)
        {
            if (!bindings.TryGetValue(path.Value, out var physical))
                bindings.Add(path.Value, physical = NodeChain.BindProtection(path, volume(path.Drive), checkpoint));
            return physical;
        }

        tempRoot = Physical(context.TempRoot);
        protectedPaths = [.. context.Protected.Select(Physical),
            .. additional.Select(path => ScanPath.TryParse(path, true, out var parsed)
                ? Physical(parsed) : throw new ScanIoException(SkipReason.ProtectionUnavailable))];
        tempAncestorExceptions = [.. context.TempAncestorExceptions.Select(Physical)];
    }

    internal SkipReason? CheckRoot(PhysicalPath path, CleanMode mode)
    {
        if (path.Parts.Any(p => IsGit(p)))
            return SkipReason.GitMetadata;
        if (path.Parts.Any(IsProtectedComponent) || IsProtected(path, mode))
            return SkipReason.ProtectedPath;
        if (mode == CleanMode.General && !tempRoot.Contains(path))
            return SkipReason.OutsideRuleScope;
        return null;
    }

    internal SkipReason? CheckEntry(WindowsNode parent, DirectoryEntry entry, CleanMode mode)
    {
        if (!ScanPath.ValidName(entry.Name))
            return SkipReason.AmbiguousPath;
        if (IsGit(entry.Name))
            return SkipReason.GitMetadata;
        if (IsProtectedComponent(entry.Name))
            return SkipReason.ProtectedPath;
        if (entry.Reparse)
            return SkipReason.ReparsePoint;
        if ((entry.Attributes & (WindowsNode.UnsafeAttributes | FileAttributes.Hidden)) != 0 ||
            !entry.Directory && (entry.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
            return SkipReason.UnsafeFile;
        var path = new PhysicalPath(parent.Identity.VolumeId, WindowsNode.Join(parent.FullPath, entry.Name)[3..].Split('\\'));
        return IsProtected(path, mode) ? SkipReason.ProtectedPath : null;
    }

    internal bool IsHiddenScanComponent(WindowsNode node, CleanMode mode)
    {
        if (node.Parent is null || (node.Initial.Attributes & FileAttributes.Hidden) == 0)
            return false;
        if (mode == CleanMode.AiDev)
            return true;
        // LocalApplicationData and ancestors may themselves be hidden. Do not waive this
        // check at or below Temp, even if a hidden descendant was explicitly selected.
        return tempRoot.Contains(new(node.Identity.VolumeId, node.FullPath[3..].Split('\\')));
    }

    private bool IsProtected(PhysicalPath path, CleanMode mode)
    {
        if (protectedPaths.Any(p => p.Contains(path)))
            return true;
        return tempAncestorExceptions.Any(p => p.Contains(path) &&
            !(mode == CleanMode.General && tempRoot.Contains(path) && p.Contains(tempRoot)));
    }

    internal static bool IsGit(string name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase);

    private static bool IsProtectedComponent(string name)
    {
        // Explicit names plus file stems/extensions. No user preference can turn these off.
        var lower = name.ToLowerInvariant();
        var parts = lower.Split(['.', '-', '_']);
        if (lower is "windows" or "program files" or "program files (x86)" or "programdata"
            or "windowsapps" or "system volume information" or "$recycle.bin" or "recovery"
            or "storage" or "workspacestorage" or "globalstorage" or "sessions" or "session"
            or "config" or "configuration" or "secrets" or "credentials" or ".ssh" or ".aws"
            or ".azure" or ".gnupg" or ".vscode" or ".idea" or ".vs" or "models" or "runtimes")
            return true;

        return lower.StartsWith(".env", StringComparison.Ordinal) || lower.StartsWith(".git", StringComparison.Ordinal)
            || lower.StartsWith("appsettings.", StringComparison.Ordinal)
            || lower.StartsWith("id_rsa", StringComparison.Ordinal) || lower.StartsWith("id_ed25519", StringComparison.Ordinal)
            || parts.Any(part => part is "secret" or "secrets" or "credential" or "credentials" or "token"
                or "tokens" or "password" or "passwords" or "session" or "sessions" or "config" or "settings")
            || parts[^1] is "pem" or "key" or "pfx" or "p12" or "kdbx" or "keystore" or "ini";
    }
}

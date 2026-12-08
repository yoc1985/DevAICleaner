using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal sealed record NpmFolderEntry(string RelativePath, bool Directory, FileIdentity Identity, FileStamp Stamp, string? Sha256);

// Inspection only. Inputs are project-relative, Entries are relative to node_modules ("" is the root).
// Neither a byte match nor a fresh observation establishes Git nonmembership or cleanup authority.
internal sealed record NpmProjectFolderEvidence(string ProjectPath, FileIdentity ProjectIdentity, string FullPath,
    ImmutableArray<NpmFolderEntry> Inputs, ImmutableArray<NpmFolderEntry> Entries);

public sealed partial class WindowsScanner
{
    internal Task<NpmProjectFolderEvidence?> InspectNpmProjectFolderAsync(ManualScanPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (plan is not PreparedManualScan
            {
                Request: { Mode: CleanMode.AiDev, Scope: ManualScopeKind.Folders, Selections.Length: 1 },
                Roots: [var selected], Preview: [{ Omission: null }]
            } prepared || !ReferenceEquals(prepared.Owner, this))
            return Task.FromResult<NpmProjectFolderEvidence?>(null);

        var wait = new ScanWait(prepared.Request.Limits.MaxElapsed, cancellationToken, null);
        return ReadAsync<NpmProjectFolderEvidence?>(wait, cancellationToken, Observe, _ => null);

        NpmProjectFolderEvidence? Observe()
        {
            void Check() => Checkpoint(wait);
            try
            {
                var (policy, catalog) = ReloadPermanentPolicy(prepared, Check);
                if (!prepared.Policy.SameAs(policy) || policy.IsDisabled(CleanMode.AiDev)
                    || prepared.Catalog is { } preview && catalog is not null && !SameDetectionPolicy(preview, catalog.Catalog))
                    return null;

                var anchor = selected.Target;
                var environment = new ScanEnvironment(context, Check, scoped: true);
                using var root = ManualRootAnchor.Open(environment, policy.Protection, anchor.Path, CleanMode.AiDev, Check, anchor.VolumeRoot);
                anchor.Match(root.Leaf, Check);
                return NpmLockedTree.Read(root.Leaf, policy.Protection, prepared.Request.Limits.MaxEntries, Check, () =>
                {
                    var (finalPolicy, finalCatalog) = ReloadPermanentPolicy(prepared, Check);
                    if (!policy.SameAs(finalPolicy) || !SameCleanupRevision(catalog, finalCatalog))
                        throw new ScanPolicyException(SkipReason.SnapshotChanged);
                    anchor.Match(root.Leaf, Check);
                });
            }
            catch (Exception ex) when (ex is ScanIoException or ScanPolicyException or IOException or InvalidDataException
                or JsonException or UnauthorizedAccessException or SecurityException or OperationCanceledException)
            {
                return null;
            }
        }
    }
}

internal static class NpmLockedTree
{
    private const int JsonLimit = 32 * 1024, ArchiveLimit = 512 * 1024, InflatedLimit = 1024 * 1024;
    private const string Manifest = "package.json", RootLock = "package-lock.json", HiddenLock = ".package-lock.json";
    private const string Modules = "node_modules";

    internal static NpmProjectFolderEvidence Read(WindowsNode project, ProtectionPolicy protection, int entriesLeft,
        Action check, Action recheckContext)
    {
        var held = new List<WindowsNode>();
        var inputs = new List<NpmFolderEntry>();
        var entries = new List<NpmFolderEntry>();
        try
        {
            project.RequireNoDirectoryDataStreams();
            var rootEntries = ObserveEntries(project);
            // Detect local install overrides by name only, without opening any npm configuration.
            Require(!rootEntries.ContainsKey(".npmrc") && !rootEntries.ContainsKey("npm-shrinkwrap.json"));
            using var manifest = Parse(ReadFile(project, Find(rootEntries, Manifest), Manifest, JsonLimit, inputs));
            var (rootName, rootVersion) = PackageId(manifest.RootElement, "private", "dependencies");
            Require(Field(manifest.RootElement, "private").ValueKind == JsonValueKind.True);
            var dependency = Single(Field(manifest.RootElement, "dependencies"));
            var name = JsonText(() => dependency.Name);
            Require(SimpleName(name));
            var spec = Text(dependency.Value);
            var packagePath = Modules + "/" + name;

            using var rootLock = Parse(ReadFile(project, Find(rootEntries, RootLock), RootLock, JsonLimit, inputs));
            var packages = LockPackages(rootLock.RootElement, rootName, rootVersion, "", packagePath);
            var rootRecord = Field(packages, "");
            Require(PackageId(rootRecord, "dependencies") == (rootName, rootVersion));
            var lockedDependency = Single(Field(rootRecord, "dependencies"));
            Require(JsonText(() => lockedDependency.Name) == name && Text(lockedDependency.Value) == spec);
            var locked = LockedPackage(Field(packages, packagePath));
            var archiveName = $"{name}-{locked.Version}.tgz";
            Require(ScanPath.ValidName(archiveName) && spec == "file:" + archiveName && locked.Resolved == spec);
            var archive = ReadFile(project, Find(rootEntries, archiveName), archiveName, ArchiveLimit, inputs);
            Require(locked.Integrity == "sha512-" + Convert.ToBase64String(SHA512.HashData(archive)));

            var tree = Open(project, Find(rootEntries, Modules), directory: true);
            entries.Add(Describe(tree, "", null));
            var treeEntries = ObserveEntries(tree);
            Require(treeEntries.Count == 2);
            using var hidden = Parse(ReadFile(tree, Find(treeEntries, HiddenLock), HiddenLock, JsonLimit, entries));
            var hiddenPackages = LockPackages(hidden.RootElement, rootName, rootVersion, packagePath);
            Require(LockedPackage(Field(hiddenPackages, packagePath)) == locked);

            var payloads = ReadArchive(archive, check);
            Require(payloads.Keys.Contains(Manifest, StringComparer.Ordinal) && payloads[Manifest].Count <= JsonLimit);
            var installed = Open(tree, Find(treeEntries, name), directory: true);
            entries.Add(Describe(installed, name, null));
            var files = ObserveEntries(installed);
            Require(files.Count == payloads.Count);
            foreach (var (fileName, expected) in payloads)
            {
                var bytes = ReadFile(installed, Find(files, fileName), name + "/" + fileName, expected.Count, entries);
                Require(bytes.AsSpan().SequenceEqual(expected.AsSpan()));
            }
            using var packageManifest = Parse(payloads[Manifest].AsMemory());
            Require(PackageId(packageManifest.RootElement) == (name, locked.Version));

            // All observed files and directories stay open through this check, denying write and delete opens.
            // Once the handles close this is only a point-in-time observation, not an atomic filesystem snapshot.
            recheckContext();
            foreach (var node in held.Prepend(project))
            {
                check();
                node.GuardChain();
                Require(node.ReadStamp() == node.Initial);
                if (node.Directory) node.RequireNoDirectoryDataStreams();
                else node.RequireUnnamedStream();
            }
            check();
            return new(project.FullPath, project.Identity, tree.FullPath,
                [.. inputs.OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)],
                [.. entries.OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)]);
        }
        finally
        {
            for (var index = held.Count - 1; index >= 0; index--)
                held[index].Dispose();
        }

        Dictionary<string, DirectoryEntry> ObserveEntries(WindowsNode parent)
        {
            var observed = new Dictionary<string, DirectoryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in parent.Entries(check))
                Require(entriesLeft-- > 0 && observed.Count < 1024 && observed.TryAdd(entry.Name, entry));
            return observed;
        }

        WindowsNode Open(WindowsNode parent, DirectoryEntry entry, bool directory)
        {
            check();
            Require(entry.Directory == directory && protection.CheckEntry(parent, entry, CleanMode.AiDev) is null);
            var node = parent.Open(entry.Name, entry.Id, exactName: true);
            held.Add(node);
            Require(node.Initial.Attributes == entry.Attributes && node.Initial.Links == 1);
            if (directory)
                node.RequireNoDirectoryDataStreams();
            return node;
        }

        byte[] ReadFile(WindowsNode parent, DirectoryEntry entry, string relative, int limit, List<NpmFolderEntry> result)
        {
            var file = Open(parent, entry, directory: false);
            var bytes = file.ReadStableBytes(limit, check);
            result.Add(Describe(file, relative, Convert.ToHexString(SHA256.HashData(bytes))));
            return bytes;
        }
    }

    private static DirectoryEntry Find(Dictionary<string, DirectoryEntry> entries, string name) =>
        entries.TryGetValue(name, out var entry) && entry.Name == name ? entry : throw Unsupported();

    private static NpmFolderEntry Describe(WindowsNode node, string path, string? sha256) =>
        new(path, node.Directory, node.Identity, node.Initial, sha256);

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes) => JsonDocument.Parse(bytes.Span.StartsWith("\uFEFF"u8)
        ? bytes[3..] : bytes, new JsonDocumentOptions { MaxDepth = 8 });

    // Closed schemas refuse any lifecycle, workspace, transitive, platform, executable or override metadata.
    private static (string Name, string Version) PackageId(JsonElement json, params string[] other)
    {
        ExactFields(json, ["name", "version", .. other]);
        var name = Text(Field(json, "name"));
        Require(SimpleName(name));
        return (name, VersionOf(Field(json, "version")));
    }

    private static JsonElement LockPackages(JsonElement json, string name, string version, params string[] locations)
    {
        Require(PackageId(json, "lockfileVersion", "requires", "packages") == (name, version));
        var format = Field(json, "lockfileVersion");
        Require(format.ValueKind == JsonValueKind.Number && format.TryGetInt32(out var value) && value == 3
            && Field(json, "requires").ValueKind == JsonValueKind.True);
        var packages = Field(json, "packages");
        ExactFields(packages, locations);
        return packages;
    }

    private static (string Version, string Resolved, string Integrity) LockedPackage(JsonElement json)
    {
        ExactFields(json, "version", "resolved", "integrity");
        return (VersionOf(Field(json, "version")), Text(Field(json, "resolved")), Text(Field(json, "integrity")));
    }

    private static void ExactFields(JsonElement json, params string[] fields)
    {
        Require(json.ValueKind == JsonValueKind.Object);
        var remaining = fields.ToHashSet(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
            Require(remaining.Remove(JsonText(() => property.Name)));
        Require(remaining.Count == 0);
    }

    private static JsonProperty Single(JsonElement json)
    {
        Require(json.ValueKind == JsonValueKind.Object);
        var iterator = json.EnumerateObject();
        Require(iterator.MoveNext());
        var result = iterator.Current;
        Require(!iterator.MoveNext());
        return result;
    }

    private static JsonElement Field(JsonElement json, string name) => json.GetProperty(name);
    private static string Text(JsonElement json) => json.ValueKind == JsonValueKind.String
        ? JsonText(() => json.GetString()!) : throw Unsupported();

    private static string JsonText(Func<string> decode)
    {
        // JsonDocument defers unescaping; malformed text may fail when materializing a name or value.
        try { return decode(); }
        catch (InvalidOperationException ex) { throw new JsonException("Invalid npm metadata text.", ex); }
    }

    private static string VersionOf(JsonElement json)
    {
        var text = Text(json);
        Require(text.Length <= 32 && Version.TryParse(text, out var version) && version is { Build: >= 0, Revision: -1 }
            && version.ToString() == text);
        return text;
    }

    private static bool SimpleName(string name) => name is not Modules && name.All(c => !char.IsAsciiLetterUpper(c)) && FlatName(name);

    private static bool FlatName(string name) => name.Length is > 0 and <= 72 && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && ScanPath.ValidName(name);

    private static Dictionary<string, ArraySegment<byte>> ReadArchive(byte[] archive, Action check)
    {
        Require(archive.Length >= 18 && archive.AsSpan().StartsWith(new byte[] { 0x1f, 0x8b, 8, 0 }));
        var bytes = new byte[InflatedLimit + 1];
        using var source = new MemoryStream(archive, writable: false);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        var length = 0;
        while (true)
        {
            check();
            var count = gzip.Read(bytes.AsSpan(length, Math.Min(bytes.Length - length, 16_384)));
            if (count == 0) break;
            length += count;
            Require(length <= InflatedLimit);
        }
        const int block = 512;
        Require(length >= 2 * block && length % block == 0 && length == BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(^4)));

        // Only the producer's flat USTAR regular-file form. Never interpret links, extensions or extraction paths.
        var files = new Dictionary<string, ArraySegment<byte>>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; offset <= length - 2 * block;)
        {
            check();
            var header = bytes.AsSpan(offset, block);
            if (Zero(header))
            {
                Require(files.Count > 0 && Zero(bytes.AsSpan(offset, length - offset)));
                return files;
            }
            Require(header[257..263].SequenceEqual("ustar\0"u8) && header[263..265].SequenceEqual("00"u8) && header[156] == (byte)'0'
                && Zero(header[157..257]) && Zero(header[345..]) && Octal(header[100..108]) == 0x1a4);
            var checksum = 8 * (byte)' ';
            foreach (var value in header[..148]) checksum += value;
            foreach (var value in header[156..]) checksum += value;
            Require(Octal(header[148..156]) == checksum);

            var end = header[..100].IndexOf((byte)0);
            Require(end > 8 && Zero(header[end..100]) && header[..8].SequenceEqual("package/"u8));
            var name = Encoding.ASCII.GetString(header[8..end]);
            Require(FlatName(name) && !name.Equals("binding.gyp", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("npm-shrinkwrap.json", StringComparison.OrdinalIgnoreCase));
            var size = Octal(header[124..136]);
            var padded = (size + block - 1) / block * block;
            offset += block;
            Require(padded <= length - offset - 2 * block && Zero(bytes.AsSpan(offset + size, padded - size))
                && files.Count < 32 && files.TryAdd(name, new ArraySegment<byte>(bytes, offset, size)));
            offset += padded;
        }
        throw Unsupported();
    }

    private static int Octal(ReadOnlySpan<byte> field)
    {
        var value = 0;
        var digits = 0;
        for (; digits < field.Length && field[digits] is >= (byte)'0' and <= (byte)'7'; digits++)
        {
            value = value * 8 + field[digits] - '0';
            Require(value <= InflatedLimit);
        }
        Require(digits > 0);
        foreach (var suffix in field[digits..])
            Require(suffix is 0 or (byte)' ');
        return value;
    }

    private static bool Zero(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyExcept((byte)0) < 0;

    private static InvalidDataException Unsupported() => new("Unsupported npm locked tree evidence.");

    private static void Require(bool accepted)
    {
        if (!accepted) throw Unsupported();
    }
}

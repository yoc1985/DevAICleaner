using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal sealed partial class ScanOperation
{
    private const string BuildTarget = "net10.0";
    private const string RuntimeTarget = ".NETCoreApp,Version=v10.0";

    private void InspectBuildOutputs(WindowsNode parent, DirectoryEntry binEntry, DirectoryEntry project,
        ManualRootAnchor root, LocalGitIndex? git)
    {
        if (Path.GetExtension(project.Name) != ".csproj")
            return;
        using var marker = OpenObserved(parent, project);
        var markerBytes = marker.ReadStableBytes(128 * 1024, Checkpoint);
        if (!IsDefaultLibrary(markerBytes))
            return;
        var ancestors = BuildAncestors(parent, root.Identity, git);
        using var bin = OpenObserved(parent, binEntry);
        RequireBuildDirectory(bin, git);
        foreach (var configEntry in bin.Entries(Checkpoint))
        {
            AdvanceEntry();
            if (configEntry is not { Name: "Debug" or "Release", Directory: true } || Excluded(bin, configEntry))
                continue;
            try
            {
                using var config = OpenObserved(bin, configEntry);
                RequireBuildDirectory(config, git);
                foreach (var targetEntry in config.Entries(Checkpoint))
                {
                    AdvanceEntry();
                    if (targetEntry is not { Name: BuildTarget, Directory: true } || Excluded(config, targetEntry))
                        continue;
                    using var target = OpenObserved(config, targetEntry);
                    RequireBuildDirectory(target, git);
                    var assembly = Path.GetFileNameWithoutExtension(marker.Name);
                    var artifacts = InspectBuildArtifacts(target, assembly, git);
                    if (artifacts is null)
                        continue;
                    git?.Guard();
                    VerifyObservation(marker);
                    VerifyObservation(target);
                    VerifyObservation(config);
                    VerifyObservation(bin);
                    if (projectFolders.Count >= request.Limits.MaxCandidates)
                        throw new StopScan(SkipReason.CandidateLimit);
                    projectFolders.Add(new(new DotnetBuildFolderObservation(target.FullPath, root.Path.Value), root,
                        parent.FullPath, parent.Identity, [new(binEntry, bin.Initial), new(configEntry, config.Initial),
                            new(targetEntry, target.Initial)], project, marker.Initial, SHA256.HashData(markerBytes), artifacts, ancestors));
                }
            }
            catch (ScanIoException ex) { Record(ex.Reason); }
        }
    }

    private (FileIdentity Identity, FileStamp Stamp)[] BuildAncestors(WindowsNode parent, FileIdentity root, LocalGitIndex? git)
    {
        var ancestors = new List<(FileIdentity, FileStamp)>();
        for (WindowsNode? node = parent; node is not null; node = node.Parent)
        {
            Checkpoint();
            if (node.Identity == root)
            {
                node.RequireNoDirectoryDataStreams();
                if (git is null && HasUnexpectedGit(node))
                    throw new ScanIoException(SkipReason.GitUnverified);
            }
            else
                RequireBuildDirectory(node, git);
            VerifyObservation(node);
            ancestors.Add((node.Identity, node.Initial));
            if (node.Identity == root)
                return [.. ancestors];
        }
        throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private void RequireBuildDirectory(WindowsNode directory, LocalGitIndex? git)
    {
        if (git?.IsGitlink(directory) == true || HasUnexpectedGit(directory))
            throw new ScanIoException(SkipReason.NestedRepository);
        if (git?.Tracks(directory) == true)
            throw new ScanIoException(SkipReason.TrackedByGit);
        directory.RequireNoDirectoryDataStreams();
    }

    private List<Artifact>? InspectBuildArtifacts(WindowsNode target, string assembly, LocalGitIndex? git)
    {
        string[] names = [assembly + ".dll", assembly + ".pdb", assembly + ".deps.json"];
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var artifacts = new List<Artifact>(names.Length);
        foreach (var entry in target.Entries(Checkpoint))
        {
            AdvanceEntry();
            if (Excluded(target, entry))
                return null;
            using var file = OpenObserved(target, entry);
            if (git?.Tracks(file) == true)
                throw new ScanIoException(SkipReason.TrackedByGit);
            if (file.Directory || !names.Contains(file.Name, StringComparer.Ordinal) || payloads.ContainsKey(file.Name))
                throw new ScanIoException(SkipReason.UnclassifiedArtifact);
            if ((file.Initial.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
                throw new ScanIoException(SkipReason.UnsafeFile);
            var payload = file.ReadStableBytes(2 * 1024 * 1024, Checkpoint);
            payloads.Add(file.Name, payload);
            artifacts.Add(new(entry, file.Initial, SHA256.HashData(payload)));
        }
        if (payloads.Count != names.Length || !MatchesBuildManifest(payloads[names[2]], assembly, names[0])
            || !MatchesBuildAssembly(payloads[names[0]], payloads[names[1]], assembly, names[1]))
            throw new ScanIoException(SkipReason.UnclassifiedArtifact);
        return artifacts;
    }

    private static bool IsDefaultLibrary(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var project = XDocument.Load(reader).Root;
            return project?.Name == "Project" && project.FirstAttribute is { Value: "Microsoft.NET.Sdk", NextAttribute: null } sdk
                && sdk.Name == "Sdk" && OnlyElement(project) is { } group && group.Name == "PropertyGroup" && !group.HasAttributes
                && OnlyElement(group) is { } framework && framework.Name == "TargetFramework" && !framework.HasAttributes
                && framework.FirstNode is XText { NodeType: XmlNodeType.Text, Value: BuildTarget, NextNode: null };
        }
        catch (XmlException) { return false; }

        static XElement? OnlyElement(XElement element) => element.Nodes()
            .Where(node => node is not XComment && (node is not XText text || !string.IsNullOrWhiteSpace(text.Value)))
            .Take(2).ToArray() is [XElement child] ? child : null;
    }

    private static bool MatchesBuildManifest(byte[] bytes, string assembly, string dll)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            var project = assembly + "/1.0.0";
            return HasKeys(root, "runtimeTarget", "compilationOptions", "targets", "libraries")
                && HasKeys(root.GetProperty("runtimeTarget"), "name", "signature")
                && root.GetProperty("runtimeTarget").GetProperty("name").GetString() == RuntimeTarget
                && root.GetProperty("runtimeTarget").GetProperty("signature").GetString() == ""
                && HasKeys(root.GetProperty("compilationOptions"))
                && HasKeys(root.GetProperty("targets"), RuntimeTarget)
                && HasKeys(root.GetProperty("targets").GetProperty(RuntimeTarget), project)
                && HasKeys(root.GetProperty("targets").GetProperty(RuntimeTarget).GetProperty(project), "runtime")
                && HasKeys(root.GetProperty("targets").GetProperty(RuntimeTarget).GetProperty(project).GetProperty("runtime"), dll)
                && HasKeys(root.GetProperty("targets").GetProperty(RuntimeTarget).GetProperty(project).GetProperty("runtime").GetProperty(dll))
                && HasKeys(root.GetProperty("libraries"), project)
                && MatchesLibrary(root.GetProperty("libraries").GetProperty(project));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }

        static bool MatchesLibrary(JsonElement library) => HasKeys(library, "type", "serviceable", "sha512")
            && library.GetProperty("type").GetString() == "project"
            && library.GetProperty("serviceable").ValueKind == JsonValueKind.False
            && library.GetProperty("sha512").GetString() == "";

        static bool HasKeys(JsonElement element, params string[] names) => element.ValueKind == JsonValueKind.Object
            && element.EnumerateObject().Count() == names.Length && names.All(name => element.TryGetProperty(name, out _));
    }

    private static bool MatchesBuildAssembly(byte[] dll, byte[] pdb, string assembly, string pdbName)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(dll, writable: false));
            var headers = pe.PEHeaders;
            if (!headers.IsDll || headers.CorHeader is not { Flags: CorFlags.ILOnly, EntryPointTokenOrRelativeVirtualAddress: 0 }
                || !pe.HasMetadata || headers.SectionHeaders.IsEmpty
                || headers.SectionHeaders.Max(section => (long)section.PointerToRawData + section.SizeOfRawData) != dll.Length)
                return false;
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                return false;
            var definition = metadata.GetAssemblyDefinition();
            if (metadata.GetString(definition.Name) != assembly || definition.Version != new Version(1, 0, 0, 0)
                || !HasBuildTarget(metadata, definition))
                return false;

            var debug = pe.ReadDebugDirectory();
            if (debug.Length != 3 || debug.Count(entry => entry.Type == DebugDirectoryEntryType.Reproducible) != 1)
                return false;
            var codeViewEntry = debug.Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
            var codeView = pe.ReadCodeViewDebugDirectoryData(codeViewEntry);
            var checksum = pe.ReadPdbChecksumDebugDirectoryData(debug.Single(entry => entry.Type == DebugDirectoryEntryType.PdbChecksum));
            if (!codeViewEntry.IsPortableCodeView || codeView.Age != 1 || Path.GetFileName(codeView.Path) != pdbName
                || checksum.AlgorithmName != "SHA256")
                return false;
            using var symbols = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb, writable: false));
            var header = symbols.GetMetadataReader().DebugMetadataHeader;
            if (header is null || new BlobContentId(header.Id) != new BlobContentId(codeView.Guid, codeViewEntry.Stamp))
                return false;

            // The deterministic compiler hashes the portable PDB with its reserved ID slot still zero.
            var normalized = (byte[])pdb.Clone();
            normalized.AsSpan(header.IdStartOffset, header.Id.Length).Clear();
            return SHA256.HashData(normalized).AsSpan().SequenceEqual(checksum.Checksum.AsSpan());
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool HasBuildTarget(MetadataReader reader, AssemblyDefinition assembly)
    {
        var matches = 0;
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
                continue;
            var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference || reader.GetString(member.Name) != ".ctor")
                continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (reader.GetString(type.Namespace) != "System.Runtime.Versioning" || reader.GetString(type.Name) != "TargetFrameworkAttribute")
                continue;
            var value = reader.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1 || value.ReadSerializedString() != RuntimeTarget || ++matches != 1)
                return false;
        }
        return matches == 1;
    }
}

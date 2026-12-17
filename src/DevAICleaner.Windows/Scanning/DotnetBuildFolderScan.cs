using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal enum DeferredBuildDisposition { Settled, Interrupted, CooperativeElapsed }

internal sealed partial class ScanOperation
{
    private const string BuildTarget = "net10.0";
    private const string RuntimeTarget = ".NETCoreApp,Version=v10.0";
    private readonly List<BuildProject> buildProjects = [];
    private readonly List<BuildProject> compilerBuildProjects = [];
    private readonly List<BuildProject> defaultBuildProjects = [];
    private readonly List<BuildProject> nullableBuildProjects = [];
    private readonly List<BuildProject> implicitBuildProjects = [];
    private Dictionary<SkipReason, int>? buildOmissions;
    private int buildEntries;
    private int firstBuildEvidence;

    internal bool HasPendingBuildInspection => buildProjects.Count != 0 && status is ScanStatus.Complete or ScanStatus.Partial;
    internal bool HasPendingDefaultBuildInspection => defaultBuildProjects.Count != 0;
    internal bool HasPendingNullableBuildInspection => nullableBuildProjects.Count != 0;
    internal bool HasPendingImplicitBuildInspection => implicitBuildProjects.Count != 0;

    internal ManualProjectScanResult CompleteBuildInspection(ManualProjectScanResult primary)
    {
        var supplemental = InspectBuildEvidence(deferReportProfiles: true);
        return primary with { ProjectFolders = ProjectFolders, BuildOmissions = supplemental.ToImmutableDictionary() };
    }

    internal ManualProjectScanResult CompleteDefaultBuildInspection(ManualProjectScanResult report)
    {
        var firstInPhase = projectFolders.Count;
        // Earlier build rows are already counted by firstBuildEvidence; charge the other report rows too.
        var otherReportCandidates = (report.Npm?.Folders.Length ?? 0) + report.BuiltObjImports.Length;
        try
        {
            InspectOptionalBuildProjects(defaultBuildProjects, LibraryMarker.DefaultProfile,
                otherReportCandidates: otherReportCandidates);
        }
        catch (StopScan ex)
        {
            projectFolders.RemoveRange(firstInPhase, projectFolders.Count - firstInPhase);
            Record(ex.Reason);
        }
        return report with { ProjectFolders = ProjectFolders, BuildOmissions = buildOmissions!.ToImmutableDictionary() };
    }

    internal ManualProjectScanResult CompleteNullableBuildInspection(ManualProjectScanResult report,
        out DeferredBuildDisposition disposition) =>
        CompleteDeferredBuildInspection(report, nullableBuildProjects, LibraryMarker.NullableProfile, out disposition);

    internal ManualProjectScanResult CompleteImplicitBuildInspection(ManualProjectScanResult report,
        out DeferredBuildDisposition disposition) =>
        CompleteDeferredBuildInspection(report, implicitBuildProjects, LibraryMarker.ImplicitProfile, out disposition);

    private ManualProjectScanResult CompleteDeferredBuildInspection(ManualProjectScanResult report,
        List<BuildProject> projects, LibraryMarker phase, out DeferredBuildDisposition disposition)
    {
        disposition = DeferredBuildDisposition.Settled;
        var firstInPhase = projectFolders.Count;
        var otherReportCandidates = (report.Npm?.Folders.Length ?? 0) + report.BuiltObjImports.Length;
        try
        {
            // Report the earlier completed cohort unchanged if the new one cannot finish
            // within either shared count cap. This rollback settles the report without refunding entries.
            if (!InspectOptionalBuildProjects(projects, phase, otherReportCandidates: otherReportCandidates,
                omissionsBeforeDeferredPhase: report.BuildOmissions))
                return report;
        }
        catch (StopScan ex)
        {
            projectFolders.RemoveRange(firstInPhase, projectFolders.Count - firstInPhase);
            Record(ex.Reason);
            disposition = ex.Reason == SkipReason.ElapsedLimit
                ? DeferredBuildDisposition.CooperativeElapsed
                : DeferredBuildDisposition.Interrupted;
        }
        return report with { ProjectFolders = ProjectFolders, BuildOmissions = buildOmissions!.ToImmutableDictionary() };
    }

    internal Dictionary<SkipReason, int> InspectBuildEvidence(bool deferOptionalProfiles = false, string? selectedProject = null,
        bool deferReportProfiles = false)
    {
        var supplemental = buildOmissions = [];
        firstBuildEvidence = projectFolders.Count;
        try
        {
            // Match and recheck the legacy collection before spending budget on optional profiles.
            InspectBuildProjects(buildProjects, LibraryMarker.Minimal);
            if (!deferOptionalProfiles)
            {
                InspectOptionalBuildProjects(compilerBuildProjects, LibraryMarker.CompilerProfile, selectedProject);
                if (!deferReportProfiles)
                {
                    InspectOptionalBuildProjects(defaultBuildProjects, LibraryMarker.DefaultProfile, selectedProject);
                    InspectOptionalBuildProjects(nullableBuildProjects, LibraryMarker.NullableProfile, selectedProject);
                    InspectOptionalBuildProjects(implicitBuildProjects, LibraryMarker.ImplicitProfile, selectedProject);
                }
            }
        }
        catch (StopScan ex)
        {
            projectFolders.RemoveRange(firstBuildEvidence, projectFolders.Count - firstBuildEvidence);
            compilerBuildProjects.Clear();
            defaultBuildProjects.Clear();
            nullableBuildProjects.Clear();
            implicitBuildProjects.Clear();
            Record(ex.Reason);
        }
        return supplemental;
    }

    private bool InspectOptionalBuildProjects(List<BuildProject> projects, LibraryMarker phase, string? selectedProject = null,
        int otherReportCandidates = 0, ImmutableDictionary<SkipReason, int>? omissionsBeforeDeferredPhase = null)
    {
        if (projects.Count == 0)
            return true;

        var firstInPhase = projectFolders.Count;
        try
        {
            InspectBuildProjects(projects.Where(project => selectedProject is null || project.ParentPath == selectedProject),
                phase, otherReportCandidates);
            return true;
        }
        catch (StopScan ex) when (IsBuildBudgetLimit(ex))
        {
            // Do not publish incomplete optional evidence or refund its budget.
            projectFolders.RemoveRange(firstInPhase, projectFolders.Count - firstInPhase);
            // Later report cohorts must start with the same omissions the caller kept.
            if (omissionsBeforeDeferredPhase is not null)
                buildOmissions = new(omissionsBeforeDeferredPhase);
            else
                Record(ex.Reason);
            Checkpoint();
            return false;
        }
    }

    private static bool IsBuildBudgetLimit(StopScan stop) =>
        stop.Reason is SkipReason.EntryLimit or SkipReason.CandidateLimit;

    private void InspectBuildProjects(IEnumerable<BuildProject> projects, LibraryMarker phase, int otherReportCandidates = 0)
    {
        var firstInPhase = projectFolders.Count;
        foreach (var project in projects)
        {
            Checkpoint();
            if (visited + buildEntries >= request.Limits.MaxEntries)
                throw new StopScan(SkipReason.EntryLimit);
            try { InspectBuildProject(project, phase, otherReportCandidates); }
            catch (ScanIoException ex) { Record(ex.Reason); }
        }

        for (var index = projectFolders.Count - 1; index >= firstInPhase; index--)
        {
            try { RecheckProjectFolder(projectFolders[index]); }
            catch (ScanIoException ex)
            {
                Record(ex.Reason);
                projectFolders.RemoveAt(index);
            }
        }
        Checkpoint();
    }

    private void AdvanceBuildEntry()
    {
        Checkpoint();
        if (visited + buildEntries >= request.Limits.MaxEntries)
            throw new StopScan(SkipReason.EntryLimit);
        buildEntries++;
    }

    private void InspectBuildProject(BuildProject project, LibraryMarker phase, int otherReportCandidates)
    {
        using var root = OpenManualAnchor(project.Root, request.Mode);
        if (!CheckGitAncestors(root))
            return;
        if (!ScanPath.TryParse(project.ParentPath, allowVolume: false, out var path))
            throw new ScanIoException(SkipReason.ObjectChanged);
        using var parent = ManualRootAnchor.Open(environment, protection, path, request.Mode, Checkpoint, project.Root.VolumeRoot);
        if (!PhysicalPath.Of(root.Leaf).Contains(PhysicalPath.Of(parent.Leaf))
            || !BuildAncestry(parent.Leaf, project.Root.Identity).SequenceEqual(project.Ancestors))
            throw new ScanIoException(SkipReason.ObjectChanged);
        using var git = OpenRootGit(root.Leaf);
        if (Excluded(parent.Leaf, project.Bin) || Excluded(parent.Leaf, project.Marker))
            return;
        if (Path.GetExtension(project.Marker.Name) != ".csproj")
            return;
        using var marker = OpenObserved(parent.Leaf, project.Marker);
        var markerBytes = marker.ReadStableBytes(128 * 1024, Checkpoint);
        var profile = ReadLibraryMarker(markerBytes);
        if (phase == LibraryMarker.Minimal)
        {
            // Routing only; reopen and prove the marker in its optional pass.
            if (profile == LibraryMarker.CompilerProfile)
                compilerBuildProjects.Add(project);
            else if (profile == LibraryMarker.DefaultProfile)
                defaultBuildProjects.Add(project);
            else if (profile == LibraryMarker.NullableProfile)
                nullableBuildProjects.Add(project);
            else if (profile == LibraryMarker.ImplicitProfile)
                implicitBuildProjects.Add(project);
        }
        if (profile == phase)
            InspectBuildOutputs(parent.Leaf, project, git, marker, markerBytes, otherReportCandidates);
    }

    // Collect only stamps from the ordinary walk; supplemental I/O must not delay the primary walk.
    private static (FileIdentity Identity, FileStamp Stamp)[] BuildAncestry(WindowsNode parent, FileIdentity root)
    {
        var ancestors = new List<(FileIdentity, FileStamp)>();
        for (WindowsNode? node = parent; node is not null; node = node.Parent)
        {
            ancestors.Add((node.Identity, node.Initial));
            if (node.Identity == root)
                return [.. ancestors];
        }
        return [];
    }

    private sealed record BuildProject(ManualRootAnchor Root, string ParentPath,
        (FileIdentity Identity, FileStamp Stamp)[] Ancestors, DirectoryEntry Bin, DirectoryEntry Marker);

    private void InspectBuildOutputs(WindowsNode parent, BuildProject project, LocalGitIndex? git,
        WindowsNode marker, byte[] markerBytes, int otherReportCandidates)
    {
        var root = project.Root;
        var binEntry = project.Bin;
        var ancestors = BuildAncestors(parent, root.Identity, git);
        using var bin = OpenObserved(parent, binEntry);
        RequireBuildDirectory(bin, git);
        foreach (var configEntry in bin.Entries(Checkpoint))
        {
            AdvanceBuildEntry();
            if (configEntry is not { Name: "Debug" or "Release", Directory: true } || Excluded(bin, configEntry))
                continue;
            try
            {
                using var config = OpenObserved(bin, configEntry);
                RequireBuildDirectory(config, git);
                foreach (var targetEntry in config.Entries(Checkpoint))
                {
                    AdvanceBuildEntry();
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
                    if (projectFolders.Count - firstBuildEvidence >=
                        request.Limits.MaxCandidates - candidatesAccepted - otherReportCandidates)
                        throw new StopScan(SkipReason.CandidateLimit);
                    projectFolders.Add(new(new DotnetBuildFolderObservation(target.FullPath, root.Path.Value), root,
                        parent.FullPath, parent.Identity, [new(binEntry, bin.Initial), new(configEntry, config.Initial),
                            new(targetEntry, target.Initial)], project.Marker, marker.Initial, SHA256.HashData(markerBytes), artifacts, ancestors));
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
            AdvanceBuildEntry();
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

    private enum LibraryMarker { Unsupported, Minimal, CompilerProfile, DefaultProfile, NullableProfile, ImplicitProfile }

    // Closed, read-only grammars. Never evaluate MSBuild or infer properties from defaults.
    private static LibraryMarker ReadLibraryMarker(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var document = XDocument.Load(reader);
            var project = document.Root;
            if (project?.Name != "Project" ||
                project.FirstAttribute is not { Value: "Microsoft.NET.Sdk", NextAttribute: null } sdk || sdk.Name != "Sdk" ||
                OnlyElement(project) is not { } group || group.Name != "PropertyGroup" || group.HasAttributes)
                return LibraryMarker.Unsupported;

            if (OnlyElement(group) is { } framework && framework.Name == "TargetFramework" && Literal(framework, BuildTarget))
                return LibraryMarker.Minimal;

            if (Content(document).Take(2).Count() != 1 || Content(project).Take(2).Count() != 1 ||
                !Literal(group.Element("TargetFramework"), BuildTarget))
                return LibraryMarker.Unsupported;

            // Exact node counts exclude duplicates and extras. Neither two-property profile
            // can be mistaken for the other or for the explicit MR35 obj profile.
            var propertyCount = Content(group).Take(5).Count();
            if (!Literal(group.Element("Nullable"), "enable"))
                return propertyCount == 2 && Literal(group.Element("ImplicitUsings"), "enable")
                    ? LibraryMarker.ImplicitProfile : LibraryMarker.Unsupported;
            if (propertyCount == 2)
                return LibraryMarker.NullableProfile;
            if (!Literal(group.Element("ImplicitUsings"), "enable"))
                return LibraryMarker.Unsupported;

            return propertyCount switch
            {
                3 => LibraryMarker.DefaultProfile,
                4 when Literal(group.Element("LangVersion"), "14.0") => LibraryMarker.CompilerProfile,
                _ => LibraryMarker.Unsupported
            };
        }
        catch (XmlException) { return LibraryMarker.Unsupported; }

        static bool Literal(XElement? property, string value) =>
            property is { HasAttributes: false, FirstNode: XText { NodeType: XmlNodeType.Text, NextNode: null } text }
            && text.Value == value;

        static IEnumerable<XNode> Content(XContainer container) => container.Nodes().Where(node =>
            node is not XText { NodeType: XmlNodeType.Text } text ||
            text.Value.Any(ch => ch is not (' ' or '\t' or '\r' or '\n')));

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

    private bool MatchesBuildAssembly(byte[] dll, byte[] pdb, string assembly, string pdbName, string? expectedPdbPath = null)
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

            // Validate structural method bodies without loading assemblies or interpreting IL.
            foreach (var handle in metadata.MethodDefinitions)
            {
                Checkpoint();
                var rva = metadata.GetMethodDefinition(handle).RelativeVirtualAddress;
                if (rva != 0)
                    _ = pe.GetMethodBody(rva);
            }

            var debug = pe.ReadDebugDirectory();
            if (debug.Length != 3 || debug.Count(entry => entry.Type == DebugDirectoryEntryType.Reproducible) != 1)
                return false;
            var codeViewEntry = debug.Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
            var codeView = pe.ReadCodeViewDebugDirectoryData(codeViewEntry);
            var checksum = pe.ReadPdbChecksumDebugDirectoryData(debug.Single(entry => entry.Type == DebugDirectoryEntryType.PdbChecksum));
            if (!codeViewEntry.IsPortableCodeView || codeView.Age != 1 || Path.GetFileName(codeView.Path) != pdbName
                || expectedPdbPath is not null && !string.Equals(codeView.Path, expectedPdbPath, StringComparison.OrdinalIgnoreCase)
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

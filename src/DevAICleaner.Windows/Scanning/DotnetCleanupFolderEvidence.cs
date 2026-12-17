using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal enum DotnetCleanupFolderKind { Debug, Release, RestoreObj, Bin }

// Read-only evidence of a supported regenerable layout, not producer authorship, Git proof or consent.
// Entries are ordinally sorted; the empty relative path is the candidate root. Compare entries by value.
internal sealed record DotnetCleanupFolderEvidence(DotnetCleanupFolderKind Kind, string FullPath, string ProjectPath,
    string SearchRoot, FileIdentity ProjectIdentity, FileIdentity MarkerIdentity, string MarkerDigest, string RestoreDigest,
    ImmutableArray<DotnetCleanupEntry> Entries)
{
    internal bool Matches(DotnetCleanupFolderEvidence other) =>
        this with { Entries = other.Entries } == other && Entries.SequenceEqual(other.Entries);
}

internal sealed record DotnetCleanupEntry(string RelativePath, bool Directory, FileIdentity Identity, FileStamp Stamp,
    string? Sha256);

public sealed partial class WindowsScanner
{
    private sealed record CompletedDotnetDiscovery(ImmutableArray<DotnetCleanupFolderEvidence> Findings);

    // Opt in separately so extra reads cannot suppress legacy file or exact-leaf reports.
    internal Task<ImmutableArray<DotnetCleanupFolderEvidence>> InspectDotnetCleanupFoldersAsync(ManualScanPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (plan is not PreparedManualScan { Request: { Mode: CleanMode.AiDev, Scope: ManualScopeKind.Folders } } prepared
            || !ReferenceEquals(prepared.Owner, this))
            return Task.FromResult(ImmutableArray<DotnetCleanupFolderEvidence>.Empty);

        var wait = new ScanWait(prepared.Request.Limits.MaxElapsed, cancellationToken, null);
        CompletedDotnetDiscovery? beforeDeferred = null;
        return ReadAsync(wait, cancellationToken,
            () => RunDotnetFolderScan(prepared, wait, deferOptionalProfiles: true).InspectWholeDotnetFolders(
                findings => Volatile.Write(ref beforeDeferred, new CompletedDotnetDiscovery(findings))),
            stop => stop == ReadStop.Elapsed && !cancellationToken.IsCancellationRequested
                ? Volatile.Read(ref beforeDeferred)?.Findings ?? []
                : []);
    }

    private ScanOperation RunDotnetFolderScan(PreparedManualScan prepared, ScanWait wait, bool deferOptionalProfiles = false)
    {
        var request = new ScanRequest(prepared.Request.Mode, prepared.Roots.Select(root => root.Target.Path.Value),
            prepared.Request.Settings, prepared.Request.Limits);
        var operation = new ScanOperation(request, context, clock, wait.IsStopped, wait,
            manual: new(prepared.Policy, prepared.Roots, prepared.Preview, _ => { }, prepared.Catalog, InspectProjectFolders: true));
        operation.Run();
        if (operation.HasPendingBuildInspection)
        {
            // Action rereads need optional-profile sources only for the exact selected project.
            var selectedProject = deferOptionalProfiles ? null : prepared.Roots[0].Target.Path.Value;
            operation.InspectBuildEvidence(deferOptionalProfiles, selectedProject);
        }
        return operation;
    }
}

internal sealed partial class ScanOperation
{
    // The permanent adapter also spends the original traversal allowance on its held tree checks.
    internal int RemainingDotnetFolderEntries => request.Limits.MaxEntries - visited - buildEntries;

    internal bool TryReserveDotnetFolderProbeEntries(int count)
    {
        if (status != ScanStatus.Complete || RemainingDotnetFolderEntries < count)
            return false;
        buildEntries += count;
        return true;
    }

    internal ImmutableArray<DotnetCleanupFolderEvidence> InspectWholeDotnetFolders(
        Action<ImmutableArray<DotnetCleanupFolderEvidence>> publishBeforeDeferred)
    {
        if (status is not (ScanStatus.Complete or ScanStatus.Partial))
            return [];

        buildOmissions ??= [];
        try
        {
            var observed = new List<(ProjectFolderEvidence Source, DotnetCleanupFolderEvidence Manifest)>();
            foreach (var evidence in projectFolders)
            {
                Checkpoint();
                if (observed.Count >= request.Limits.MaxCandidates - candidatesAccepted)
                    return [];
                try { observed.Add((evidence, ReadWholeDotnetFolder(evidence))); }
                catch (ScanIoException ex) { Record(ex.Reason); }
            }

            // After all candidates have been observed, check them again within the same budget.
            // A read-only sweep is not atomic; action-time checks must still reopen the target.
            var result = ImmutableArray.CreateBuilder<DotnetCleanupFolderEvidence>();
            var buildSources = new List<ProjectFolderEvidence>();
            foreach (var (source, manifest) in observed)
            {
                Checkpoint();
                try
                {
                    var refreshed = ReadWholeDotnetFolder(source);
                    if (!refreshed.Matches(manifest))
                        throw new ScanIoException(SkipReason.ObjectChanged);
                    result.Add(refreshed);
                    if (source.Observation is DotnetBuildFolderObservation)
                        buildSources.Add(source);
                }
                catch (ScanIoException ex) { Record(ex.Reason); }
            }
            Checkpoint();

            // Whole bins still account for every on-disk child, not just the findings above.
            // Finish each earlier whole-bin pass before spending budget on the next profile.
            var completed = result.ToImmutable();
            try
            {
                InspectWholeBins(buildSources, result);
                completed = result.ToImmutable();
                InspectOptionalWholeBins(compilerBuildProjects, LibraryMarker.CompilerProfile);
                InspectOptionalWholeBins(defaultBuildProjects, LibraryMarker.DefaultProfile);
                if (CanInspectOptionalWholeBins(nullableBuildProjects))
                {
                    Checkpoint();
                    if (!TryInspectDeferredWholeBins(nullableBuildProjects, LibraryMarker.NullableProfile))
                        return completed;
                }
                if (CanInspectOptionalWholeBins(implicitBuildProjects))
                    TryInspectDeferredWholeBins(implicitBuildProjects, LibraryMarker.ImplicitProfile);
                return completed;
            }
            catch (StopScan ex) when (IsBuildBudgetLimit(ex))
            {
                Checkpoint();
                return completed;
            }

            bool CanInspectOptionalWholeBins(List<BuildProject> projects) =>
                projects.Count != 0 && result.Count < request.Limits.MaxCandidates - candidatesAccepted;

            bool TryInspectDeferredWholeBins(List<BuildProject> projects, LibraryMarker phase)
            {
                // Publish only the last fully rechecked cohort, never the mutable builder.
                publishBeforeDeferred(completed);
                try
                {
                    InspectOptionalWholeBins(projects, phase);
                    return true;
                }
                catch (StopScan ex) when (ex.Reason == SkipReason.ElapsedLimit) { return false; }
            }

            void InspectOptionalWholeBins(List<BuildProject> projects, LibraryMarker phase)
            {
                if (!CanInspectOptionalWholeBins(projects))
                    return;
                var firstInPhase = projectFolders.Count;
                InspectOptionalBuildProjects(projects, phase);
                if (InspectWholeBins(projectFolders.Skip(firstInPhase), result,
                    requireComplete: phase == LibraryMarker.ImplicitProfile) && result.Count > completed.Length)
                    completed = result.ToImmutable();
            }
        }
        catch (StopScan) { return []; }
    }

    private bool InspectWholeBins(IEnumerable<ProjectFolderEvidence> buildSources,
        ImmutableArray<DotnetCleanupFolderEvidence>.Builder result, bool requireComplete = false)
    {
        var bins = new List<(ProjectFolderEvidence[] Sources, DotnetCleanupFolderEvidence Manifest)>();
        foreach (var project in buildSources.GroupBy(source => (source.Root, source.ParentPath)))
        {
            Checkpoint();
            if (result.Count + bins.Count >= request.Limits.MaxCandidates - candidatesAccepted)
            {
                // The final optional cohort must not publish just its first few bins.
                if (requireComplete)
                    return false;
                break;
            }
            var sources = project.ToArray();
            try { bins.Add((sources, ReadWholeBinFolder(sources))); }
            catch (ScanIoException ex) { Record(ex.Reason); }
        }

        foreach (var (sources, manifest) in bins)
        {
            Checkpoint();
            try
            {
                var refreshed = ReadWholeBinFolder(sources);
                if (!refreshed.Matches(manifest))
                    throw new ScanIoException(SkipReason.ObjectChanged);
                result.Add(refreshed);
            }
            catch (ScanIoException ex) { Record(ex.Reason); }
        }
        Checkpoint();
        return true;
    }

    internal DotnetCleanupFolderEvidence? ReadSelectedDotnetFolder(DotnetCleanupFolderEvidence finding,
        Action<WindowsNode, WindowsNode> verifyContext)
    {
        if (status != ScanStatus.Complete || candidatesAccepted >= request.Limits.MaxCandidates)
            return null;

        try
        {
            if (finding.Kind == DotnetCleanupFolderKind.Bin)
            {
                var sources = new List<ProjectFolderEvidence>();
                foreach (var source in projectFolders)
                {
                    Checkpoint();
                    if (source.ParentPath == finding.ProjectPath && source.Observation is DotnetBuildFolderObservation)
                        sources.Add(source);
                }
                if (sources.Count == 0)
                    return null;

                var fresh = ReadWholeDotnetFolder(sources[0], verifyContext, [.. sources]);
                return fresh.Matches(finding) ? fresh : null;
            }
            if (finding.Kind != DotnetCleanupFolderKind.RestoreObj)
                return null;

            foreach (var source in projectFolders)
            {
                Checkpoint();
                if (source.ParentPath != finding.ProjectPath || source.Observation.FullPath != finding.FullPath)
                    continue;

                var fresh = ReadWholeDotnetFolder(source, verifyContext);
                return fresh.Matches(finding) ? fresh : null;
            }
            return null;
        }
        catch (StopScan) { return null; }
    }

    private DotnetCleanupFolderEvidence ReadWholeBinFolder(ProjectFolderEvidence[] sources) =>
        ReadWholeDotnetFolder(sources[0], binSources: sources);

    private DotnetCleanupFolderEvidence ReadWholeDotnetFolder(ProjectFolderEvidence evidence,
        Action<WindowsNode, WindowsNode>? verifyContext = null, ProjectFolderEvidence[]? binSources = null)
    {
        // The existing recognizers admitted these exact payloads during this read. Reopen them
        // and require that the larger tree is closed, including the configuration directory.
        var build = evidence.Observation is DotnetBuildFolderObservation;
        RequireLayout(build ? IsBuildLayout(evidence) : evidence is { Directories: [{ Entry.Name: "obj" }], Artifacts.Count: 5 });
        using var root = OpenManualAnchor(evidence.Root, request.Mode);
        if (!CheckGitAncestors(root) || !ScanPath.TryParse(evidence.ParentPath, false, out var path))
            throw new ScanIoException(SkipReason.GitUnverified);
        using var project = ManualRootAnchor.Open(environment, protection, path, request.Mode, Checkpoint, evidence.Root.VolumeRoot);
        var parent = project.Leaf;
        if (parent.Identity != evidence.ParentIdentity || !PhysicalPath.Of(root.Leaf).Contains(PhysicalPath.Of(parent)))
            throw new ScanIoException(SkipReason.ObjectChanged);
        using var git = OpenRootGit(root.Leaf);
        var ancestors = BuildAncestors(parent, root.Leaf.Identity, git);
        if (evidence.BuildAncestors is { } original && !ancestors.SequenceEqual(original))
            throw new ScanIoException(SkipReason.ObjectChanged);
        RefuseDirectoryBuildOverrides(parent);

        using var marker = OpenIncluded(parent, evidence.MarkerEntry);
        var markerBytes = marker.ReadStableBytes(128 * 1024, Checkpoint);
        var markerDigest = SHA256.HashData(markerBytes);
        if (marker.Initial != evidence.MarkerStamp || !markerDigest.AsSpan().SequenceEqual(evidence.MarkerDigest))
            throw new ScanIoException(SkipReason.ObjectChanged);
        RequireLayout(Path.GetExtension(marker.Name) == ".csproj");
        var profile = ReadLibraryMarker(markerBytes);
        RequireLayout(profile == LibraryMarker.Minimal ||
            build && binSources is not null &&
            profile is LibraryMarker.CompilerProfile or LibraryMarker.DefaultProfile or LibraryMarker.NullableProfile
                or LibraryMarker.ImplicitProfile);

        using var first = OpenDirectory(parent, evidence.Directories[0]);
        var candidate = first;
        var kind = DotnetCleanupFolderKind.RestoreObj;
        var manifest = new List<DotnetCleanupEntry>();
        var held = new List<WindowsNode>();
        try
        {
            Dictionary<string, byte[]> restore;
            if (build)
            {
                if (binSources is not null)
                {
                    ReadBinConfigurations(binSources);
                    kind = DotnetCleanupFolderKind.Bin;
                }
                else
                {
                    candidate = ReadConfiguration(evidence, "");
                    kind = candidate.Name == "Debug" ? DotnetCleanupFolderKind.Debug : DotnetCleanupFolderKind.Release;
                }
                restore = ReadBinRestoreSet(parent, marker, git, held);
            }
            else
                restore = ReadArtifacts(first, evidence.Artifacts, "");

            manifest.Add(Describe(candidate, "", null));
            RequireLayout(MatchesPinnedRestore(restore, marker.Name));
            var restoreDigest = BuildDigest(writer =>
            {
                foreach (var (name, bytes) in restore.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    writer.Write(name);
                    writer.Write(SHA256.HashData(bytes));
                }
            });

            verifyContext?.Invoke(parent, candidate);
            git?.Guard();
            for (var index = held.Count - 1; index >= 0; index--)
                VerifyObservation(held[index]);
            VerifyObservation(marker);
            VerifyObservation(first);
            VerifyObservation(parent);
            root.Leaf.GuardChain();
            return new(kind, candidate.FullPath, parent.FullPath, evidence.Root.Path.Value, parent.Identity, marker.Identity,
                Convert.ToHexString(markerDigest), restoreDigest, [.. manifest.OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)]);
        }
        finally
        {
            for (var index = held.Count - 1; index >= 0; index--)
                held[index].Dispose();
        }

        void ReadBinConfigurations(ProjectFolderEvidence[] sources)
        {
            var remaining = new Dictionary<string, ProjectFolderEvidence>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                Checkpoint();
                RequireLayout(IsBuildLayout(source) && source.ParentIdentity == evidence.ParentIdentity
                    && source.Directories[0] == evidence.Directories[0]
                    && source.MarkerEntry == evidence.MarkerEntry && source.MarkerStamp == evidence.MarkerStamp
                    && source.MarkerDigest.AsSpan().SequenceEqual(markerDigest)
                    && source.BuildAncestors?.SequenceEqual(ancestors) == true
                    && remaining.TryAdd(source.Directories[1].Entry.Name, source));
            }
            foreach (var entry in first.Entries(Checkpoint))
            {
                AdvanceBuildEntry();
                if (!remaining.Remove(entry.Name, out var source) || entry != source.Directories[1].Entry)
                    throw new ScanIoException(SkipReason.UnclassifiedArtifact);
                var config = ReadConfiguration(source, entry.Name);
                manifest.Add(Describe(config, entry.Name, null));
            }
            RequireLayout(remaining.Count == 0);
        }

        WindowsNode ReadConfiguration(ProjectFolderEvidence source, string prefix)
        {
            var config = OpenDirectory(first, source.Directories[1]);
            held.Add(config);
            var targetSnapshot = source.Directories[2];
            var count = 0;
            foreach (var entry in config.Entries(Checkpoint))
            {
                AdvanceBuildEntry();
                RequireLayout(++count == 1 && entry == targetSnapshot.Entry);
            }
            RequireLayout(count == 1);

            var target = OpenDirectory(config, targetSnapshot);
            held.Add(target);
            var relativeTarget = Path.Combine(prefix, BuildTarget);
            manifest.Add(Describe(target, relativeTarget, null));
            var payloads = ReadArtifacts(target, source.Artifacts, relativeTarget);
            var assembly = Path.GetFileNameWithoutExtension(marker.Name);
            var pdb = Path.Combine(parent.FullPath, "obj", config.Name, BuildTarget, assembly + ".pdb");
            RequireLayout(MatchesBuildAssembly(payloads[assembly + ".dll"], payloads[assembly + ".pdb"],
                assembly, assembly + ".pdb", pdb));
            return config;
        }

        Dictionary<string, byte[]> ReadArtifacts(WindowsNode container, List<Artifact> artifacts, string prefix)
        {
            var remaining = artifacts.ToDictionary(item => item.Entry.Name, StringComparer.Ordinal);
            var payloads = new Dictionary<string, byte[]>(remaining.Count, StringComparer.Ordinal);
            foreach (var entry in container.Entries(Checkpoint))
            {
                AdvanceBuildEntry();
                RequireLayout(remaining.Remove(entry.Name, out var artifact) && entry == artifact.Entry && !entry.Directory);
                var file = OpenIncluded(container, entry);
                held.Add(file);
                if (git?.Tracks(file) == true)
                    throw new ScanIoException(SkipReason.TrackedByGit);
                var bytes = file.ReadStableBytes(2 * 1024 * 1024, Checkpoint);
                var digest = SHA256.HashData(bytes);
                if (file.Initial != artifact.Stamp || !digest.AsSpan().SequenceEqual(artifact.Digest))
                    throw new ScanIoException(SkipReason.ObjectChanged);
                payloads.Add(file.Name, bytes);
                manifest.Add(Describe(file, Path.Combine(prefix, file.Name), Convert.ToHexString(digest)));
            }
            RequireLayout(remaining.Count == 0);
            return payloads;
        }

        WindowsNode OpenDirectory(WindowsNode containing, DirectorySnapshot snapshot)
        {
            var node = OpenIncluded(containing, snapshot.Entry);
            try
            {
                if (node.Initial != snapshot.Stamp)
                    throw new ScanIoException(SkipReason.ObjectChanged);
                RequireBuildDirectory(node, git);
                return node;
            }
            catch
            {
                node.Dispose();
                throw;
            }
        }
    }

    private static bool IsBuildLayout(ProjectFolderEvidence source) => source.Directories is
        [{ Entry.Name: "bin" }, { Entry.Name: "Debug" or "Release" }, { Entry.Name: BuildTarget }];

    private Dictionary<string, byte[]> ReadBinRestoreSet(WindowsNode project, WindowsNode marker, LocalGitIndex? git,
        List<WindowsNode> held)
    {
        WindowsNode? obj = null;
        foreach (var entry in project.Entries(Checkpoint))
        {
            AdvanceBuildEntry();
            if (entry is { Name: "obj", Directory: true })
                obj = OpenIncluded(project, entry);
            if (obj is not null)
            {
                held.Add(obj);
                break;
            }
        }
        if (obj is null)
            throw new ScanIoException(SkipReason.MissingProjectContext);
        RequireBuildDirectory(obj, git);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in obj.Entries(Checkpoint))
        {
            AdvanceBuildEntry();
            // This sibling is not part of the bin manifest and may hold built intermediates.
            if (!ScanPolicy.IsRecognizedRestoreName(entry.Name, marker.Name))
                continue;
            var file = OpenIncluded(obj, entry);
            held.Add(file);
            var bytes = file.ReadStableBytes(2 * 1024 * 1024, Checkpoint);
            RequireLayout(ScanPolicy.IsRestoreArtifact(file.Name, bytes, marker.FullPath, obj.FullPath)
                && files.TryAdd(file.Name, bytes));
        }
        RequireLayout(files.Count == 5);
        return files;
    }

    private void RefuseDirectoryBuildOverrides(WindowsNode project)
    {
        for (WindowsNode? ancestor = project; ancestor is not null; ancestor = ancestor.Parent)
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props" })
            {
                Checkpoint();
                try { using var present = ancestor.Open(name); }
                catch (ScanIoException ex) when (ex.NotFound) { continue; }
                throw new ScanIoException(SkipReason.UnclassifiedArtifact);
            }
    }

    private WindowsNode OpenIncluded(WindowsNode parent, DirectoryEntry entry)
    {
        if (Excluded(parent, entry) || (entry.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
            throw new ScanIoException(SkipReason.UnsafeFile);
        var node = OpenObserved(parent, entry);
        if (node.Initial.Attributes == entry.Attributes && node.Initial.Links == 1)
            return node;
        node.Dispose();
        throw new ScanIoException(SkipReason.UnsafeFile);
    }

    private static DotnetCleanupEntry Describe(WindowsNode node, string path, string? digest) =>
        new(path, node.Directory, node.Identity, node.Initial, digest);

    private static void RequireLayout(bool accepted)
    {
        if (!accepted)
            throw new ScanIoException(SkipReason.UnclassifiedArtifact);
    }

    private static bool MatchesPinnedRestore(Dictionary<string, byte[]> payloads, string projectName)
    {
        // These bytes already passed the closed package-free restore parsers. Require the exact
        // target/pinned SDK cohort, and that both independent restore records describe the same graph.
        using var assets = JsonDocument.Parse(payloads["project.assets.json"]);
        using var spec = JsonDocument.Parse(payloads[projectName + ".nuget.dgspec.json"]);
        var project = assets.RootElement.GetProperty("project");
        var restore = project.GetProperty("restore");
        var frameworks = project.GetProperty("frameworks");
        return assets.RootElement.GetProperty("version").GetInt32() == 4
            && project.GetProperty("version").GetString() == "1.0.0"
            && restore.TryGetProperty("SdkAnalysisLevel", out var sdk) && sdk.GetString() == "11.0.100"
            && frameworks.TryGetProperty(BuildTarget, out var target)
            && target.GetProperty("runtimeIdentifierGraphPath").GetString() is { } graph
            && graph.Replace('/', '\\').EndsWith(@"\sdk\11.0.100\PortableRuntimeIdentifierGraph.json", StringComparison.OrdinalIgnoreCase)
            && JsonElement.DeepEquals(project, spec.RootElement.GetProperty("projects").EnumerateObject().Single().Value);
    }
}

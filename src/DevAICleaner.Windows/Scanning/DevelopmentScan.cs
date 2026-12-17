using System.Security.Cryptography;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

internal sealed partial class ScanOperation
{
    private void WalkDevelopment(WindowsNode directory, LocalGitIndex? git, int depth = 0)
    {
        try
        {
            DirectoryEntry? obj = null, marker = null, bin = null;
            var inspectBuildOutput = factoryEnabled && manual?.InspectProjectFolders == true;
            var objCount = 0;
            var markerCount = 0;
            foreach (var entry in directory.Entries(Checkpoint))
            {
                AdvanceEntry();
                var isObj = entry.Name.Equals(catalog.IntermediateDirectory, StringComparison.OrdinalIgnoreCase);
                var isMarker = ScanPolicy.IsProjectMarker(entry.Name, catalog);
                if (isObj)
                    objCount++;
                if (isMarker)
                    markerCount++;
                if (Excluded(directory, entry, npmBranch: true))
                    continue;

                if (inspectBuildOutput && entry is { Name: "bin", Directory: true })
                    bin = entry;

                if (isObj)
                {
                    if (entry.Directory)
                    {
                        RecordNpmOmission(SkipReason.MissingProjectContext);
                        obj = entry;
                        if (MayMatchCustom(depth + 1, directory: true))
                        {
                            try
                            {
                                using var child = OpenObserved(directory, entry);
                                if (git?.IsGitlink(child) == true)
                                    Record(SkipReason.NestedRepository);
                                else
                                    ConsiderCustom(child, depth + 1, git);
                            }
                            catch (ScanIoException ex) { Record(ex.Reason); }
                        }
                    }
                    continue;
                }
                if (isMarker && !entry.Directory)
                {
                    marker = entry;
                }
                if (!entry.Directory)
                {
                    if (MayMatchCustom(depth + 1, directory: false))
                    {
                        try
                        {
                            using var file = OpenObserved(directory, entry);
                            ConsiderCustom(file, depth + 1, git);
                        }
                        catch (ScanIoException ex) { Record(ex.Reason); }
                    }
                    continue;
                }

                try
                {
                    using var child = OpenObserved(directory, entry);
                    if (git?.IsGitlink(child) == true)
                    {
                        Record(SkipReason.NestedRepository);
                        RecordNpmOmission(SkipReason.NestedRepository);
                        continue;
                    }
                    if (!HasUnexpectedGit(child, npmBranch: true))
                    {
                        if (entry.Name == "node_modules")
                            StageNpmProject(directory, child, entry);
                        ConsiderCustom(child, depth + 1, git);
                        WalkDevelopment(child, git, depth + 1);
                    }
                }
                catch (ScanIoException ex)
                {
                    Record(ex.Reason);
                    RecordNpmOmission(ex.Reason);
                }
            }

            if (factoryEnabled && obj is { } intermediate)
            {
                if (objCount != 1 || markerCount != 1 || marker is not { } project)
                    Record(SkipReason.MissingProjectContext);
                else
                    try { InspectObj(directory, intermediate, project, git); }
                    catch (ScanIoException ex) { Record(ex.Reason); }
            }

            if (manual?.InspectBuiltObj == true && factoryEnabled && objCount == 1 && markerCount == 1 &&
                obj is { Name: "obj" } exactObj && marker is { } objMarker && activeManualRoot is { } objRoot)
                StageBuiltObjProject(directory, objRoot.Target, exactObj, objMarker);

            if (bin is { } build && markerCount == 1 && marker is { } sdkProject && activeManualRoot is { } root)
                buildProjects.Add(new(root.Target, directory.FullPath, BuildAncestry(directory, root.Target.Identity), build, sdkProject));
        }
        catch (ScanIoException ex)
        {
            Record(ex.Reason);
            RecordNpmOmission(ex.Reason);
        }
    }

    private void InspectObj(WindowsNode parent, DirectoryEntry intermediate, DirectoryEntry project, LocalGitIndex? git)
    {
        Checkpoint();
        using var obj = OpenObserved(parent, intermediate);
        if (git?.IsGitlink(obj) == true)
        {
            Record(SkipReason.NestedRepository);
            return;
        }
        if (HasUnexpectedGit(obj))
            return;

        using var marker = OpenObserved(parent, project);
        var markerBytes = marker.ReadStableBytes(128 * 1024, Checkpoint);
        if (!ScanPolicy.IsSdkProject(markerBytes))
        {
            Record(SkipReason.MissingProjectContext);
            return;
        }

        // A tree is an all-or-nothing proof. Limit memory and emit nothing from an incomplete proof.
        var staged = new List<Artifact>(5);
        var assetsFound = false;
        var projectName = marker.Name;
        foreach (var entry in obj.Entries(Checkpoint))
        {
            AdvanceEntry();
            if (Excluded(obj, entry))
                return;
            if (entry.Directory || !ScanPolicy.IsRecognizedRestoreName(entry.Name, projectName))
            {
                // Still account for tracked names before reporting unclassified content.
                if (git is not null && !entry.Directory)
                {
                    using var suspect = OpenObserved(obj, entry);
                    if (git.Tracks(suspect))
                    {
                        Record(SkipReason.TrackedByGit);
                        return;
                    }
                }
                Record(SkipReason.UnclassifiedArtifact);
                return;
            }

            using var file = OpenObserved(obj, entry);
            if (git?.Tracks(file) == true)
            {
                Record(SkipReason.TrackedByGit);
                return;
            }
            if (candidatesAccepted + staged.Count >= request.Limits.MaxCandidates)
                throw new StopScan(SkipReason.CandidateLimit);
            if (file.Initial.Links != 1 || (file.Initial.Attributes & WindowsNode.UnsafeFileAttributes) != 0
                || file.Initial.Size > 2 * 1024 * 1024)
            {
                Record(SkipReason.UnsafeFile);
                return;
            }

            var payload = file.ReadStableBytes(2 * 1024 * 1024, Checkpoint);
            if (!ScanPolicy.IsRestoreArtifact(file.Name, payload, marker.FullPath, obj.FullPath))
            {
                Record(SkipReason.UnclassifiedArtifact);
                return;
            }
            staged.Add(new(entry, file.Initial, SHA256.HashData(payload)));
            assetsFound |= file.Name == "project.assets.json";
        }

        if (!assetsFound)
        {
            Record(SkipReason.UnclassifiedArtifact);
            return;
        }

        // Hold the handful of accepted sibling handles for the final evidence check and publication.
        var verified = new List<WindowsNode>(staged.Count);
        try
        {
            foreach (var artifact in staged)
            {
                Checkpoint();
                var file = OpenObserved(obj, artifact.Entry);
                verified.Add(file);
                if (file.Initial != artifact.Stamp
                    || !SHA256.HashData(file.ReadStableBytes(2 * 1024 * 1024, Checkpoint)).AsSpan().SequenceEqual(artifact.Digest))
                    throw new ScanIoException(SkipReason.ObjectChanged);
            }
            if (!CheckGitBoundary())
                return;
            VerifyObservation(parent);
            VerifyObservation(obj);
            VerifyObservation(marker);

            var tree = BuildDigest(writer =>
            {
                WriteIdentity(writer, marker.Identity);
                WriteStamp(writer, marker.Initial);
                writer.Write(SHA256.HashData(markerBytes));
                WriteStamp(writer, obj.Initial);
                foreach (var artifact in staged.OrderBy(a => a.Entry.Name, StringComparer.Ordinal))
                {
                    writer.Write(artifact.Entry.Name);
                    writer.Write(artifact.Entry.Id.ToByteArray());
                    WriteStamp(writer, artifact.Stamp);
                    writer.Write(artifact.Digest);
                }
            });
            foreach (var file in verified)
            {
                VerifyObservation(file);
                // A recognized shape and matching snapshot do not prove that the SDK wrote it.
                Publish(file, CandidateKind.InspectionOnly, SnapshotOf(file, tree),
                    git is null ? SkipReason.ArtifactProvenanceUnverified : SkipReason.GitUnverified);
            }
            if (manual?.InspectProjectFolders == true && activeManualRoot is { } root)
            {
                // Publishing file progress can call out; recheck while all handles are still held.
                if (!CheckGitBoundary())
                    return;
                VerifyObservation(parent);
                VerifyObservation(marker);
                foreach (var file in verified)
                    VerifyObservation(file);
                VerifyObservation(obj);
                projectFolders.Add(new(new DotnetRestoreFolderObservation(obj.FullPath, root.Target.Path.Value), root.Target,
                    parent.FullPath, parent.Identity, [new(intermediate, obj.Initial)], project, marker.Initial,
                    SHA256.HashData(markerBytes), staged));
            }
        }
        finally
        {
            foreach (var file in verified)
                file.Dispose();
        }

        bool CheckGitBoundary()
        {
            for (var dir = obj; dir is not null; dir = dir.Parent)
                if (!ReferenceEquals(dir, git?.Root) && HasUnexpectedGit(dir))
                    return false;
            git?.Guard();
            return true;
        }
    }

    private string SnapshotOf(WindowsNode node, string? extra) =>
        DevelopmentSnapshotOf(node, catalog, rule, extra);

    internal static string DevelopmentSnapshotOf(WindowsNode node, ScanCatalog catalog, ScanRule rule,
        string? extra) => BuildDigest(writer =>
    {
        writer.Write(catalog.Version);
        writer.Write(rule.Id);
        writer.Write(node.FullPath);
        for (WindowsNode? part = node; part is not null; part = part.Parent)
        {
            writer.Write(part.Name);
            WriteIdentity(writer, part.Identity);
        }
        WriteStamp(writer, node.Initial);
        writer.Write(extra ?? "");
    });

    private static string BuildDigest(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        write(writer);
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void WriteIdentity(BinaryWriter writer, FileIdentity identity)
    {
        writer.Write(identity.VolumeId.ToByteArray());
        writer.Write(identity.VolumeSerial);
        writer.Write(identity.FileId.ToByteArray());
    }

    private static void WriteStamp(BinaryWriter writer, FileStamp stamp)
    {
        writer.Write(stamp.Created);
        writer.Write(stamp.Written);
        writer.Write(stamp.Changed);
        writer.Write(stamp.Size);
        writer.Write((int)stamp.Attributes);
        writer.Write(stamp.Links);
    }

    // Reopen with no-follow handles after all roots and progress callbacks have run.
    // Keep only small stamps and digests, not permanent handles or action authority.
    private void RecheckProjectFolder(ProjectFolderEvidence evidence)
    {
        using var root = OpenManualAnchor(evidence.Root, request.Mode);
        if (!ScanPath.TryParse(evidence.ParentPath, allowVolume: false, out var path))
            throw new ScanIoException(SkipReason.ObjectChanged);
        using var parentChain = ManualRootAnchor.Open(environment, protection, path, request.Mode, Checkpoint,
            evidence.Root.VolumeRoot);
        var parent = parentChain.Leaf;
        if (parent.Identity != evidence.ParentIdentity || !PhysicalPath.Of(root.Leaf).Contains(PhysicalPath.Of(parent)))
            throw new ScanIoException(SkipReason.ObjectChanged);
        if (evidence.BuildAncestors is not null && !CheckGitAncestors(root))
            throw new ScanIoException(SkipReason.GitUnverified);
        using var git = evidence.BuildAncestors is null ? null : OpenRootGit(root.Leaf);
        if (evidence.BuildAncestors is { } ancestors)
        {
            if (!BuildAncestors(parent, root.Leaf.Identity, git).SequenceEqual(ancestors))
                throw new ScanIoException(SkipReason.ObjectChanged);
        }
        using var marker = OpenObserved(parent, evidence.MarkerEntry);
        if (marker.Initial != evidence.MarkerStamp
            || !SHA256.HashData(marker.ReadStableBytes(128 * 1024, Checkpoint)).AsSpan().SequenceEqual(evidence.MarkerDigest))
            throw new ScanIoException(SkipReason.ObjectChanged);
        RecheckDirectory(parent, 0);
        VerifyObservation(marker);
        if (evidence.BuildAncestors is not null)
        {
            BuildAncestors(parent, root.Leaf.Identity, git);
            git?.Guard();
        }
        root.Leaf.GuardChain();

        void RecheckDirectory(WindowsNode containing, int index)
        {
            var snapshot = evidence.Directories[index];
            if (evidence.BuildAncestors is not null && Excluded(containing, snapshot.Entry))
                throw new ScanIoException(SkipReason.ObjectChanged);
            using var directory = OpenObserved(containing, snapshot.Entry);
            if (directory.Initial != snapshot.Stamp)
                throw new ScanIoException(SkipReason.ObjectChanged);
            if (evidence.BuildAncestors is not null)
                RequireBuildDirectory(directory, git);
            if (index + 1 == evidence.Directories.Length)
                RecheckArtifacts(directory, evidence.Artifacts, evidence.BuildAncestors is not null, git);
            else
                RecheckDirectory(directory, index + 1);
            VerifyObservation(directory);
        }
    }

    private void RecheckArtifacts(WindowsNode directory, List<Artifact> artifacts, bool build, LocalGitIndex? git)
    {
        var remaining = artifacts.ToDictionary(artifact => artifact.Entry.Name, StringComparer.Ordinal);
        var opened = new List<WindowsNode>(artifacts.Count);
        try
        {
            foreach (var entry in directory.Entries(Checkpoint))
            {
                if (build)
                    AdvanceBuildEntry();
                if (!remaining.Remove(entry.Name, out var observed) || observed.Entry != entry || build && Excluded(directory, entry))
                    throw new ScanIoException(SkipReason.ObjectChanged);
                var file = OpenObserved(directory, entry);
                opened.Add(file);
                if (git?.Tracks(file) == true)
                    throw new ScanIoException(SkipReason.TrackedByGit);
                if (file.Initial != observed.Stamp
                    || !SHA256.HashData(file.ReadStableBytes(2 * 1024 * 1024, Checkpoint)).AsSpan().SequenceEqual(observed.Digest))
                    throw new ScanIoException(SkipReason.ObjectChanged);
            }
            if (remaining.Count != 0)
                throw new ScanIoException(SkipReason.ObjectChanged);
            git?.Guard();
            foreach (var file in opened)
                VerifyObservation(file);
        }
        finally
        {
            foreach (var file in opened)
                file.Dispose();
        }
    }

    private sealed record ProjectFolderEvidence(ProjectFolderObservation Observation, ManualRootAnchor Root,
        string ParentPath, FileIdentity ParentIdentity, DirectorySnapshot[] Directories,
        DirectoryEntry MarkerEntry, FileStamp MarkerStamp, byte[] MarkerDigest, List<Artifact> Artifacts,
        (FileIdentity Identity, FileStamp Stamp)[]? BuildAncestors = null);

    private readonly record struct DirectorySnapshot(DirectoryEntry Entry, FileStamp Stamp);
    private readonly record struct Artifact(DirectoryEntry Entry, FileStamp Stamp, byte[] Digest);
}

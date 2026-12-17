using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Read-only evidence for S5, not a lock or a cleanup decision. Recompute and compare
// immediately before the action, alongside separate scope, identity and manifest checks.
internal sealed record ProjectFolderGitEvidence
{
    private ProjectFolderGitEvidence(FileIdentity project, FileIdentity worktree, FileIdentity candidate,
        string repositoryRelativePath, string metadataDigest)
    {
        Project = project;
        Worktree = worktree;
        Candidate = candidate;
        RepositoryRelativePath = repositoryRelativePath;
        MetadataDigest = metadataDigest;
    }

    internal FileIdentity Project { get; }
    internal FileIdentity Worktree { get; }
    internal FileIdentity Candidate { get; }
    internal string RepositoryRelativePath { get; }
    internal string MetadataDigest { get; }

    internal static ProjectFolderGitEvidence? Probe(WindowsNode project, string relativeCandidate, Action checkpoint) =>
        Probe(project, relativeCandidate, checkpoint, held: null);

    // The adapter owns these already verified, exclusive handles; the proof cannot close them.
    internal static ProjectFolderGitEvidence? ProbeHeld(WindowsNode project, string relativeCandidate,
        IReadOnlyCollection<WindowsNode> held, Action checkpoint) =>
        relativeCandidate is "obj" or "bin" && held.Count is >= 2 and <= 11
            ? Probe(project, relativeCandidate, checkpoint, held) : null;

    // Separate direct-file entrypoint; folder admission continues to accept only its exact allowlist.
    internal static ManualFileGitEvidence? ProbeFile(WindowsNode project, WindowsNode leaf, Action checkpoint)
    {
        if (project.Parent is null || !project.Directory || leaf.Directory ||
            !ReferenceEquals(leaf.Parent, project) || !ConventionalName(leaf.Name))
            return null;
        try
        {
            using var observation = new Observation(checkpoint, null);
            var proof = observation.Observe(project, leaf.Name, leaf);
            return new(proof.Project, proof.Worktree, proof.Candidate, proof.RepositoryRelativePath, proof.MetadataDigest);
        }
        catch (Exception ex) when (ex is ScanIoException or IOException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static ProjectFolderGitEvidence? Probe(WindowsNode project, string relativeCandidate, Action checkpoint,
        IReadOnlyCollection<WindowsNode>? held)
    {
        // The per-configuration cases remain internal during the admission migration.
        if (relativeCandidate is not ("obj" or "bin" or "bin/Debug" or "bin/Release") || project.Parent is null || !project.Directory)
            return null;
        try
        {
            using var observation = new Observation(checkpoint, held);
            return observation.Observe(project, relativeCandidate);
        }
        catch (Exception ex) when (ex is ScanIoException or IOException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool IsAtOrBelow(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.Length > folder.Length && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    // Restrict Git metadata names to ASCII Windows components; do not guess the NTFS
    // upcase mapping for Unicode, DOS aliases, device names, or Git's .git aliases.
    internal static bool ConventionalName(string name) => ScanPath.ValidName(name) && !ProtectionPolicy.IsGit(name)
        && name.All(ch => ch is >= ' ' and <= '~');

    private static ScanIoException Unknown() => new(SkipReason.GitUnverified);

    private sealed class Observation(Action checkpoint, IReadOnlyCollection<WindowsNode>? held) : IDisposable
    {
        private const int MaxHandles = 512;
        private const int MaxEntries = 32_768;
        private const int MaxCompressedObjectBytes = 256 * 1024;
        private const int MaxObjectBytes = 512 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly List<WindowsNode> nodes = [];
        private readonly Dictionary<(WindowsNode Parent, string Name), WindowsNode>? unvisited = held is null ? null : [];
        private readonly List<(WindowsNode Parent, string Name)> absent = [];
        private readonly Dictionary<string, WindowsNode> buckets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> trees = new(StringComparer.Ordinal);
        private readonly HashSet<(int Depth, string Name)> aliasChecks = [];
        private readonly IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private int entries;
        private int compressedRemaining = 2 * 1024 * 1024;
        private int expandedRemaining = 4 * 1024 * 1024;

        internal ProjectFolderGitEvidence Observe(WindowsNode project, string relative, WindowsNode? leaf = null)
        {
            RequireConventionalEnvironment();
            project.GuardChain();
            if (held is not null)
                foreach (var node in held)
                    if (node.Parent is not { } parent || !unvisited!.TryAdd((parent, node.Name), node))
                        throw Unknown();
            var (worktree, git, prefix) = Bind(project);
            var path = prefix + relative;
            if (!ScanPath.TryParse(@"X:\" + path.Replace('/', '\\'), false, out _))
                throw Unknown();
            var candidate = project;
            foreach (var part in relative.Split('/'))
            {
                if (candidate != project)
                    ForbidBareRepository(candidate);
                candidate = leaf is not null ? leaf : unvisited is null ? Directory(candidate, part, exactName: false)
                    : Borrow(candidate, part, expected: null);
                if (leaf is null)
                    Forbid(candidate, ".git");
            }
            var chain = new Stack<WindowsNode>();
            for (var node = candidate; node != worktree; node = node.Parent!)
                chain.Push(node);
            var candidateChain = chain.ToArray();

            Forbid(git, "commondir", "gitdir", "worktrees", "config.worktree", "packed-refs", "reftable", "shallow",
                "modules", "HEAD.lock", "index.lock", "config.lock", "packed-refs.lock");
            RequireConventionalConfig(Read(git, "config", 4096));
            var refs = Directory(git, "refs");
            Forbid(refs, "replace");
            Forbid(Directory(git, "info"), "grafts", "sparse-checkout");
            var objects = Directory(git, "objects");
            Forbid(objects, "object-map");
            Forbid(Directory(objects, "info"), "alternates", "http-alternates");
            if (Directory(objects, "pack").Entries(checkpoint).Any())
                throw Unknown();

            LocalGitIndex.VisitFolderPaths(Read(git, "index", LocalGitIndex.MaximumBytes), checkpoint,
                indexed => CheckPath(indexed, directory: false, path, candidateChain));
            var head = ResolveHead(git, refs);
            var tree = CommitTree(ReadObject(objects, head, "commit"));
            CheckTree(objects, tree, "", path, candidateChain, 0);
            if (leaf is null)
                CheckNested(candidate);
            if (unvisited is { Count: not 0 })
                throw Unknown();

            // NTFS share-read pins the consumed objects; parent checks also catch newly
            // published metadata and nested repositories that were absent on first pass.
            foreach (var (parent, name) in absent)
            {
                checkpoint();
                using var unexpected = TryOpen(parent, name);
                if (unexpected is not null)
                    throw Unknown();
            }
            if (held is not null)
                foreach (var node in held)
                {
                    checkpoint();
                    node.RequireLiveFileIdentity();
                    RequireUnchanged(node);
                }
            foreach (var node in nodes)
            {
                checkpoint();
                RequireUnchanged(node);
            }
            if (leaf is not null)
            {
                leaf.RequireLiveFileIdentity();
                RequireUnchanged(leaf);
            }
            RequireConventionalEnvironment();
            checkpoint();
            return new(project.Identity, worktree.Identity, candidate.Identity, path, Convert.ToHexString(digest.GetHashAndReset()));
        }

        private (WindowsNode Worktree, WindowsNode Git, string Prefix) Bind(WindowsNode project)
        {
            WindowsNode? owner = null;
            WindowsNode? git = null;
            for (WindowsNode? ancestor = project; ancestor is not null; ancestor = ancestor.Parent)
            {
                checkpoint();
                if (ProtectionPolicy.IsGit(ancestor.Name))
                    throw Unknown();
                if (ancestor.Parent is not null)
                    ForbidBareRepository(ancestor);
                var marker = TryOpen(ancestor, ".git");
                if (marker is null)
                {
                    absent.Add((ancestor, ".git"));
                    continue;
                }
                Keep(marker);
                if (git is not null || !marker.Directory || marker.Name != ".git" || ancestor.Parent is null)
                    throw Unknown();
                marker.RequireNoDirectoryDataStreams();
                Record(marker);
                (owner, git) = (ancestor, marker);
            }
            if (owner is null || git is null)
                throw Unknown();
            var names = new Stack<string>();
            for (var node = project; node != owner; node = node.Parent!)
            {
                if (!ConventionalName(node.Name))
                    throw Unknown();
                names.Push(node.Name);
            }
            return (owner, git, names.Count == 0 ? "" : string.Join('/', names) + "/");
        }

        private void CheckNested(WindowsNode directory)
        {
            ForbidBareRepository(directory);
            foreach (var entry in directory.Entries(checkpoint))
            {
                CountEntry();
                if (!ScanPath.ValidName(entry.Name) || ProtectionPolicy.IsGit(entry.Name) || entry.Reparse)
                    throw Unknown();
                if (unvisited is not null)
                {
                    var child = Borrow(directory, entry.Name, entry);
                    if (child.Directory)
                        CheckNested(child);
                }
                else if (entry.Directory)
                    CheckNested(Directory(directory, entry.Name, id: entry.Id));
            }
        }

        private WindowsNode Borrow(WindowsNode parent, string name, DirectoryEntry? expected)
        {
            checkpoint();
            // Match the exact name under this very parent handle, then corroborate the live
            // path and identity. For descendants the directory listing must agree as well.
            if (!unvisited!.Remove((parent, name), out var node) ||
                (expected is { } entry
                    ? node.Identity.FileId != entry.Id || node.Initial.Attributes != entry.Attributes
                    : !node.Directory))
                throw Unknown();
            RequireUnchanged(node);
            node.RequireLiveFileIdentity();
            if (node.Directory)
                node.RequireNoDirectoryDataStreams();
            return node;
        }

        private static void RequireUnchanged(WindowsNode node)
        {
            node.GuardChain();
            if (node.ReadStamp() != node.Initial)
                throw Unknown();
        }

        private void ForbidBareRepository(WindowsNode directory)
        {
            foreach (var marker in new[] { "HEAD", "objects" })
            {
                checkpoint();
                using var node = TryOpen(directory, marker);
                if (node is not null)
                    continue;
                absent.Add((directory, marker));
                return;
            }
            Forbid(directory, "refs", "reftable");
        }

        private static void RequireConventionalEnvironment()
        {
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
                if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
                    throw Unknown();
        }

        // Git's repository-discovery worktree binding comes from local configuration.
        // Accept a single literal [core] section and only the ordinary init settings.
        private static void RequireConventionalConfig(ReadOnlySpan<byte> bytes)
        {
            var lines = Ascii(bytes).Split('\n');
            var core = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r').Trim(' ', '\t');
                if (line.Length == 0)
                    continue;
                if (!core && line.Equals("[core]", StringComparison.OrdinalIgnoreCase))
                {
                    core = true;
                    continue;
                }
                var separator = line.IndexOf('=');
                if (!core || separator < 1)
                    throw Unknown();
                var key = line[..separator].TrimEnd(' ', '\t').ToLowerInvariant();
                var value = line[(separator + 1)..].TrimStart(' ', '\t').ToLowerInvariant();
                if (!seen.Add(key) || !(key switch
                    {
                        "repositoryformatversion" => value == "0",
                        "bare" => value == "false",
                        "filemode" or "ignorecase" or "logallrefupdates" or "symlinks" => value is "true" or "false",
                        _ => false
                    }))
                    throw Unknown();
            }
            if (!seen.Contains("repositoryformatversion") || !seen.Contains("bare"))
                throw Unknown();
        }

        private string ResolveHead(WindowsNode git, WindowsNode refs)
        {
            var head = SingleLine(Read(git, "HEAD", ScanPath.MaxLength));
            const string branchPrefix = "ref: refs/heads/";
            if (!head.StartsWith(branchPrefix, StringComparison.Ordinal))
                return RequireObjectId(head);

            var branch = head[branchPrefix.Length..].Split('/');
            if (branch.Length > 16 || branch.Any(name => !ConventionalName(name) || name.StartsWith('.')
                || name.Contains("..", StringComparison.Ordinal) || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
                || name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '_'))))
                throw Unknown();
            var parent = Directory(refs, "heads");
            foreach (var name in branch[..^1])
            {
                Forbid(parent, name + ".lock");
                parent = Directory(parent, name);
            }
            Forbid(parent, branch[^1] + ".lock");
            return RequireObjectId(SingleLine(Read(parent, branch[^1], 42)));
        }

        private string CommitTree(byte[] commit)
        {
            var text = Utf8.GetString(commit);
            var boundary = text.IndexOf("\n\n", StringComparison.Ordinal);
            if (boundary < 0 || text.Contains('\0'))
                throw Unknown();
            var lines = text[..boundary].Split('\n');
            if (lines.Length < 3 || !lines[0].StartsWith("tree ", StringComparison.Ordinal)
                || !IdentityLine(lines[^2], "author ") || !IdentityLine(lines[^1], "committer "))
                throw Unknown();
            for (var i = 1; i < lines.Length - 2; i++)
            {
                checkpoint();
                if (!lines[i].StartsWith("parent ", StringComparison.Ordinal))
                    throw Unknown();
                RequireObjectId(lines[i][7..]);
            }
            return RequireObjectId(lines[0][5..]);
        }

        private static bool IdentityLine(string line, string prefix)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal) || line.Any(char.IsControl))
                return false;
            var open = line.IndexOf(" <", prefix.Length, StringComparison.Ordinal);
            var close = line.LastIndexOf("> ", StringComparison.Ordinal);
            if (open <= prefix.Length || close <= open + 2)
                return false;
            var parts = line[(close + 2)..].Split(' ');
            return parts.Length == 2 && parts[0].Length > 0 && parts[0].All(char.IsAsciiDigit)
                && parts[1].Length == 5 && parts[1][0] is '+' or '-' && parts[1][1..].All(char.IsAsciiDigit)
                && !line.AsSpan(prefix.Length, open - prefix.Length).ContainsAny('<', '>')
                && !line.AsSpan(open + 2, close - open - 2).ContainsAny('<', '>');
        }

        private void CheckTree(WindowsNode objects, string id, string prefix, string candidate,
            WindowsNode[] candidateChain, int depth)
        {
            if (depth >= ScanPath.MaxDepth)
                throw Unknown();
            if (!trees.TryGetValue(id, out var payload))
                trees.Add(id, payload = ReadObject(objects, id, "tree"));
            var data = payload.AsSpan();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var previous = "";
            while (!data.IsEmpty)
            {
                CountEntry();
                var separator = data[..Math.Min(data.Length, 7)].IndexOf((byte)' ');
                if (separator <= 0)
                    throw Unknown();
                var mode = Ascii(data[..separator]);
                if (mode is not ("40000" or "100644" or "100755" or "120000" or "160000"))
                    throw Unknown();
                data = data[(separator + 1)..];
                var end = data[..Math.Min(data.Length, 256)].IndexOf((byte)0);
                if (end <= 0 || data.Length - end < 21)
                    throw Unknown();
                var name = Ascii(data[..end]);
                var directory = mode == "40000";
                var ordering = directory ? name + "/" : name;
                if (!ConventionalName(name) || !names.Add(name) || string.CompareOrdinal(previous, ordering) >= 0)
                    throw Unknown();
                previous = ordering;
                var path = prefix + name;
                var oid = data.Slice(end + 1, 20);
                if (path.Length + 3 > ScanPath.MaxLength || !oid.ContainsAnyExcept((byte)0))
                    throw Unknown();
                CheckPath(path, directory, candidate, candidateChain);
                if (directory)
                    CheckTree(objects, Convert.ToHexStringLower(oid), path + "/", candidate, candidateChain, depth + 1);
                data = data[(end + 21)..];
            }
        }

        private void CheckPath(string path, bool directory, string candidate, WindowsNode[] candidateChain)
        {
            if (IsAtOrBelow(path, candidate) || !directory && IsAtOrBelow(candidate, path))
                throw new ScanIoException(SkipReason.TrackedByGit);

            // A custom NTFS 8.3 alias need not contain '~'. Test the first divergent
            // component on the pinned chain. Open refuses aliases and reparse points.
            var remaining = path.AsSpan();
            foreach (var node in candidateChain)
            {
                var separator = remaining.IndexOf('/');
                var name = separator < 0 ? remaining : remaining[..separator];
                if (!name.Equals(node.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (name.Length <= 12 && aliasChecks.Add((node.Depth, name.ToString())))
                    {
                        checkpoint();
                        if (aliasChecks.Count > 1024)
                            throw Unknown();
                        var spelling = name.ToString();
                        using var other = TryOpen(node.Parent!, spelling);
                        if (other is null)
                            absent.Add((node.Parent!, spelling));
                        else if (other.Identity == node.Identity)
                            throw Unknown();
                    }
                    return;
                }
                if (separator < 0)
                    return;
                remaining = remaining[(separator + 1)..];
            }
        }

        private byte[] ReadObject(WindowsNode objects, string id, string kind)
        {
            var bucket = id[..2];
            if (!buckets.TryGetValue(bucket, out var directory))
                buckets.Add(bucket, directory = Directory(objects, bucket));
            var compressed = Read(directory, id[2..], Math.Min(MaxCompressedObjectBytes, compressedRemaining));
            compressedRemaining -= compressed.Length;
            using var source = new ExactZlibInput(compressed, checkpoint);
            using var zlib = new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true);
            using var output = new MemoryStream();
            Span<byte> buffer = stackalloc byte[8192];
            int count;
            while ((count = zlib.Read(buffer)) != 0)
            {
                checkpoint();
                if (output.Length + count > MaxObjectBytes || (expandedRemaining -= count) < 0)
                    throw Unknown();
                output.Write(buffer[..count]);
            }
            var raw = output.ToArray().AsSpan();
            if (source.Position != source.Length || Convert.ToHexStringLower(SHA1.HashData(raw)) != id)
                throw Unknown();
            var headerEnd = raw[..Math.Min(raw.Length, 32)].IndexOf((byte)0);
            if (headerEnd <= 0 || !raw[..headerEnd].SequenceEqual(Encoding.ASCII.GetBytes(
                FormattableString.Invariant($"{kind} {raw.Length - headerEnd - 1}"))))
                throw Unknown();
            return raw[(headerEnd + 1)..].ToArray();
        }

        private void CountEntry()
        {
            checkpoint();
            if (++entries > MaxEntries)
                throw Unknown();
        }

        private static string RequireObjectId(string value)
        {
            if (value.Length != 40 || value.All(ch => ch == '0')
                || value.Any(ch => ch is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw Unknown();
            return value;
        }

        private static string SingleLine(ReadOnlySpan<byte> bytes)
        {
            var line = Ascii(bytes);
            if (!line.EndsWith('\n'))
                throw Unknown();
            line = line[..^1];
            return line.EndsWith('\r') ? line[..^1] : line;
        }

        private static string Ascii(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
                if (value is not (>= 32 and <= 126 or (byte)'\n' or (byte)'\r' or (byte)'\t'))
                    throw Unknown();
            return Encoding.ASCII.GetString(bytes);
        }

        private void Forbid(WindowsNode parent, params string[] names)
        {
            foreach (var name in names)
            {
                checkpoint();
                using var unexpected = TryOpen(parent, name);
                if (unexpected is not null)
                    throw Unknown();
                absent.Add((parent, name));
            }
        }

        private static WindowsNode? TryOpen(WindowsNode parent, string name)
        {
            try { return parent.Open(name); }
            catch (ScanIoException ex) when (ex.NotFound) { return null; }
        }

        private WindowsNode Directory(WindowsNode parent, string name, bool exactName = true, Guid? id = null)
        {
            checkpoint();
            var node = Keep(parent.Open(name, id));
            if (!node.Directory || exactName && node.Name != name)
                throw Unknown();
            node.RequireNoDirectoryDataStreams();
            return node;
        }

        private byte[] Read(WindowsNode parent, string name, int maximum)
        {
            checkpoint();
            var node = Keep(parent.Open(name));
            if (node.Name != name)
                throw Unknown();
            var bytes = node.ReadStableBytes(maximum, checkpoint);
            Record(node);
            digest.AppendData(SHA256.HashData(bytes));
            return bytes;
        }

        private void Record(WindowsNode node)
        {
            var header = string.Create(CultureInfo.InvariantCulture,
                $"{node.FinalPath}\n{node.Identity.VolumeId:N}/{node.Identity.VolumeSerial:X}/{node.Identity.FileId:N}\n{node.Initial.Created}/{node.Initial.Written}/{node.Initial.Changed}\n");
            digest.AppendData(Encoding.UTF8.GetBytes(header));
        }

        private WindowsNode Keep(WindowsNode node)
        {
            if (nodes.Count < MaxHandles)
            {
                nodes.Add(node);
                return node;
            }
            node.Dispose();
            throw Unknown();
        }

        public void Dispose()
        {
            for (var i = nodes.Count - 1; i >= 0; i--)
                nodes[i].Dispose();
            digest.Dispose();
        }
    }

    // ZLibStream can read ahead or return EOF for an incomplete stream. Feed exactly
    // one byte at a time (bounded above), and reject any read past physical EOF.
    private sealed class ExactZlibInput(byte[] bytes, Action checkpoint) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
                return 0;
            if (Position == Length)
                throw Unknown();
            if ((Position & 1023) == 0)
                checkpoint();
            buffer[0] = (byte)base.ReadByte();
            return 1;
        }
    }
}

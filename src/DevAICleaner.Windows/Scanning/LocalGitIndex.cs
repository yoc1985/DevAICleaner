using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Reads only the conventional index through a pinned, no-follow handle. Never invokes Git, resolves
// its config, evaluates ignore rules, or treats index nonmembership as proof against HEAD.
internal sealed class LocalGitIndex : IDisposable
{
    internal const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly WindowsNode gitDirectory;
    private readonly WindowsNode index;
    private readonly HashSet<string> registeredPaths;
    private readonly HashSet<string> gitlinks;
    internal WindowsNode Root { get; }

    private LocalGitIndex(WindowsNode root, WindowsNode gitDirectory, WindowsNode index,
        HashSet<string> registeredPaths, HashSet<string> gitlinks)
    {
        Root = root;
        this.gitDirectory = gitDirectory;
        this.index = index;
        this.registeredPaths = registeredPaths;
        this.gitlinks = gitlinks;
    }

    internal static WindowsNode? Probe(WindowsNode directory)
    {
        try { return directory.Open(".git"); }
        catch (ScanIoException ex) when (ex.NotFound) { return null; }
    }

    internal static LocalGitIndex Read(WindowsNode root, WindowsNode gitDirectory, Action checkpoint)
    {
        var index = gitDirectory.Open("index");
        try
        {
            var bytes = index.ReadStableBytes(MaximumBytes, checkpoint);
            var (registered, links) = Parse(bytes, checkpoint);
            return new(root, gitDirectory, index, registered, links);
        }
        catch
        {
            index.Dispose();
            throw;
        }
    }

    internal bool Tracks(WindowsNode node) => registeredPaths.Contains(Relative(node));
    internal bool IsGitlink(WindowsNode node) => gitlinks.Contains(Relative(node));

    private string Relative(WindowsNode node) => node.FinalPath[(Root.FinalPath.Length + 1)..].Replace('\\', '/');

    internal void Guard()
    {
        index.GuardChain();
        if (index.ReadStamp() != index.Initial)
            throw new ScanIoException(SkipReason.GitUnverified);
    }

    // Keep the existing consumers' interpretation unchanged. The folder probe additionally
    // rejects ambiguous Windows paths/stages before interpreting the same index entries.
    internal static void VisitFolderPaths(ReadOnlySpan<byte> bytes, Action checkpoint, Action<string> visit)
    {
        var (paths, _) = Parse(bytes, checkpoint, requireUnambiguous: true);
        foreach (var path in paths)
        {
            checkpoint();
            visit(path);
        }
    }

    private static (HashSet<string>, HashSet<string>) Parse(ReadOnlySpan<byte> bytes, Action checkpoint,
        bool requireUnambiguous = false)
    {
        static ScanIoException Unknown() => new(SkipReason.GitUnverified);
        if (bytes.Length < 32)
            throw Unknown();
        var data = bytes[..^20];
        if (!data[..4].SequenceEqual("DIRC"u8) || !SHA1.HashData(data).AsSpan().SequenceEqual(bytes[^20..]))
            throw Unknown();
        var version = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        var count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        if (version is not (2 or 3) || count > 32_768)
            throw Unknown();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = requireUnambiguous
            ? new Dictionary<string, (string Spelling, bool Directory)>(StringComparer.OrdinalIgnoreCase)
            : null;
        var offset = 12;
        ReadOnlySpan<byte> previous = [];
        var previousStage = 0;
        for (var i = 0u; i < count; i++)
        {
            checkpoint();
            if (data.Length - offset < 64)
                throw Unknown();
            var entry = data[offset..];
            var mode = BinaryPrimitives.ReadUInt32BigEndian(entry[24..]);
            var flags = BinaryPrimitives.ReadUInt16BigEndian(entry[60..]);
            if (mode is not (0x81A4 or 0x81ED or 0xA000 or 0xE000))
                throw Unknown();
            var nameStart = 62;
            if ((flags & 0x4000) != 0)
            {
                if (version != 3 || (BinaryPrimitives.ReadUInt16BigEndian(entry[62..]) & ~0x6000) != 0)
                    throw Unknown();
                nameStart += 2;
            }

            var length = entry[nameStart..Math.Min(entry.Length, nameStart + ScanPath.MaxLength + 1)].IndexOf((byte)0);
            if (length <= 0 || (flags & 0xFFF) != Math.Min(length, 0xFFF))
                throw Unknown();
            var entrySize = (nameStart + length + 8) & ~7;
            if (entrySize > entry.Length || entry[(nameStart + length)..entrySize].ContainsAnyExcept((byte)0))
                throw Unknown();
            var name = entry.Slice(nameStart, length);
            var order = previous.SequenceCompareTo(name);
            if (order > 0)
                throw Unknown();

            string path;
            try { path = Utf8.GetString(name); }
            catch (DecoderFallbackException) { throw Unknown(); }
            if (!ScanPath.TryParse(@"X:\" + path.Replace('/', '\\'), false, out var parsed)
                || path.Contains('\\') || path.EndsWith('/') || parsed.Parts.Any(ProtectionPolicy.IsGit))
                throw Unknown();
            if (prefixes is not null)
            {
                var stage = (flags >> 12) & 3;
                if (!entry.Slice(40, 20).ContainsAnyExcept((byte)0)
                    || order == 0 && (previousStage == 0 || stage <= previousStage))
                    throw Unknown();
                previousStage = stage;
                var end = 0;
                foreach (var part in parsed.Parts)
                {
                    checkpoint();
                    if (!ProjectFolderGitEvidence.ConventionalName(part))
                        throw Unknown();
                    end += part.Length;
                    var spelling = path[..end];
                    var value = (spelling, end < path.Length);
                    if ((!prefixes.TryAdd(spelling, value) && prefixes[spelling] != value) || prefixes.Count > 32_768)
                        throw Unknown();
                    end++;
                }
            }
            previous = name;
            paths.Add(path);
            if (mode == 0xE000)
                links.Add(path);
            offset += entrySize;
        }

        var knownExtensions = 0;
        while (offset != data.Length)
        {
            checkpoint();
            if (data.Length - offset < 8 || data[offset] is < (byte)'A' or > (byte)'Z')
                throw Unknown(); // Required extensions include split and sparse indexes.
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
            if (size > data.Length - offset - 8)
                throw Unknown();
            if (requireUnambiguous)
            {
                // Cache-tree and resolve-undo are optional and do not supply current paths.
                var signature = data.Slice(offset, 4);
                var flag = signature.SequenceEqual("TREE"u8) ? 1 : signature.SequenceEqual("REUC"u8) ? 2 : 0;
                if (flag == 0 || (knownExtensions & flag) != 0)
                    throw Unknown();
                knownExtensions |= flag;
            }
            offset += 8 + (int)size;
        }

        return (paths, links);
    }

    public void Dispose()
    {
        index.Dispose();
        gitDirectory.Dispose();
    }
}

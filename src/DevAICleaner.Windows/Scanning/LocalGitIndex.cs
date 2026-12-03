using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Reads only the conventional index through a pinned, no-follow handle. Never invokes Git, resolves
// its config, evaluates ignore rules, or treats index nonmembership as proof against HEAD.
internal sealed class LocalGitIndex : IDisposable
{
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
            var bytes = index.ReadStableBytes(2 * 1024 * 1024, checkpoint);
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

    private static (HashSet<string>, HashSet<string>) Parse(ReadOnlySpan<byte> bytes, Action checkpoint)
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
        var offset = 12;
        ReadOnlySpan<byte> previous = [];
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
            if (previous.SequenceCompareTo(name) > 0)
                throw Unknown();
            previous = name;

            string path;
            try { path = Utf8.GetString(name); }
            catch (DecoderFallbackException) { throw Unknown(); }
            if (!ScanPath.TryParse(@"X:\" + path.Replace('/', '\\'), false, out var parsed)
                || path.Contains('\\') || path.EndsWith('/') || parsed.Parts.Any(ProtectionPolicy.IsGit))
                throw Unknown();
            paths.Add(path);
            if (mode == 0xE000)
                links.Add(path);
            offset += entrySize;
        }

        while (offset != data.Length)
        {
            checkpoint();
            if (data.Length - offset < 8 || data[offset] is < (byte)'A' or > (byte)'Z')
                throw Unknown(); // Required extensions include split and sparse indexes.
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
            if (size > data.Length - offset - 8)
                throw Unknown();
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

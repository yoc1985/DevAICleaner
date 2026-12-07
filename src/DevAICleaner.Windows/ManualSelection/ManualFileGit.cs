using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Windows.ManualSelection;

internal static class ManualFileGit
{
    internal static void RequireNoLocalEvidence(WindowsNode directory, Action checkpoint)
    {
        // Case-insensitive lookups on a directory verified not to be case-sensitive.
        // A visible marker is enough: never read its content, parse an index, or follow it.
        if (Present(".git") || Present("commondir") || Present("gitdir") ||
            Present("packed-refs") || Present("reftable"))
            throw new ScanIoException(SkipReason.GitMetadata);

        // Conservative recognition of visible bare/admin layouts, not a census of Git.
        var head = Present("HEAD");
        var objects = Present("objects");
        var refs = Present("refs");
        if (objects && refs || head && (objects || refs || Present("config") || Present("index") ||
            Present("logs") || Present("hooks") || Present("info")))
            throw new ScanIoException(SkipReason.GitMetadata);

        bool Present(string name)
        {
            checkpoint();
            try
            {
                using var marker = directory.Open(name);
                return true;
            }
            catch (ScanIoException ex) when (ex.NotFound) { return false; }
            catch (ScanIoException) { throw new ScanIoException(SkipReason.GitUnverified); }
        }
    }
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DevAICleaner.Windows.Recycle;

// Reference harness only. Compile this partial alongside the production Recycle/*.cs
// in the isolated test assembly, never in the Windows product project. This tests the
// exact shipped flags, STA, owner, callback and receipt code without keeping a second copy.
internal sealed partial class SafeRecycleBinService
{
    // A deadline ends observation only. The caller must retain the original
    // completion task; null is not a rejection or permission to clean up/retry.
    internal static async Task<RecycleResult?> ObserveCompletionAsync(Task<RecycleResult> completion, TimeSpan timeout)
    {
        using var timer = new CancellationTokenSource();
        Task deadline = Task.Delay(timeout, timer.Token);
        await Task.WhenAny(completion, deadline).ConfigureAwait(false);
        if (!completion.IsCompleted)
            return null;

        await timer.CancelAsync().ConfigureAwait(false);
        return await completion.ConfigureAwait(false);
    }

    // Test only: deliberately bypass quota/NukeOnDelete, never the ordinary-path checks,
    // exact owner guard or production flags. No production code uses a test environment.
    internal Task<RecycleResult> ProbeShellWithoutPreflightAsync(string path) => RunInStaAsync(() =>
    {
        string? fixtureRoot = Environment.GetEnvironmentVariable("DEV_AICLEANER_RECYCLE_TEST_ROOT");
        if (Environment.GetEnvironmentVariable("DEV_AICLEANER_RECYCLE_TEST_OVERSIZED") != "1" ||
            string.IsNullOrEmpty(fixtureRoot) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot)), StringComparison.OrdinalIgnoreCase) ||
            !TryResolveLocalFile(path, out string root, out _, out _) ||
            !Path.GetFileName(path).StartsWith("DevAICleaner_Oversized_", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".bin", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(path)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot)), StringComparison.OrdinalIgnoreCase))
            return new(RecycleStatus.Refused, "La prueba nativa requiere un archivo sintético aislado y autorización explícita.");

        int hr = QueryRecycleBin(root, out long itemCount);
        if (hr != 0 || itemCount != 0)
            return new(RecycleStatus.Refused, $"La prueba nativa requiere una Papelera vacía y consultable (0x{hr:X8}).");

        return InvokeShell(path, static () => true, CancellationToken.None);
    });

    internal static int QueryRecycleBin(string root, out long itemCount) =>
        QueryRecycleBin(root, out itemCount, out _);
}

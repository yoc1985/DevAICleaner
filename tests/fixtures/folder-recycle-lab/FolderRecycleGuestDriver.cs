using System.Diagnostics;
using System.Text;
using DevAICleaner.Core;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

// TEST ONLY. Compiled solely by FolderRecycleGuestDriver=true, never by the normal test build.
internal static class FolderRecycleGuestDriver
{
    private static readonly string Kit = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Invoke-FolderRecycleLab.ps1"));

    private static async Task<int> Main(string[] args)
    {
        if (args is [])
        {
            Console.WriteLine("PREFLIGHT_ONLY: sin acción. Use solo el RunId nuevo y sellado del kit.");
            return 0;
        }
        if (args.Length > 2 || args[0].Length != 32 ||
            args[0].Any(ch => !char.IsAsciiHexDigitLower(ch)) ||
            args.Length == 2 && args[1] is not ("--recycle" or "--record"))
        {
            Console.Error.WriteLine("Usage: DevAICleaner.Scan.Tests.dll [RunId [--recycle | --record]]");
            return 2;
        }

        var id = args[0];
        var record = args is [_, "--record"];
        var recycle = args is [_, "--recycle"];
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            // Reuse the kit's Guest/Control, exact spelling, owner and sealed inventory checks.
            // Keep the host-only recorder on a disjoint path; it cannot select native transport.
            var input = await ReadKitAsync(id, record, "AdapterInput", lifetime.Token);
            var run = Path.Combine(record ? Environment.GetEnvironmentVariable("TMPDIR")! : @"C:\FolderRecycleRuns", $"lab-{id}");
            var project = Path.Combine(run, "project");
            var target = Path.Combine(project, input.Kind);
            var settings = Path.Combine(run, "settings.json");
            var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
                new ScanProtectionContext(Path.Combine(run, "tmp"), [], settings), TimeProvider.System);
            var preparation = await scanner.PrepareManualAsync(new(CleanMode.AiDev, ManualScopeKind.Folders, [project]),
                lifetime.Token);
            if (preparation.Status != ScanStatus.Complete || preparation.Plan is not { } plan)
                return Refuse("REVIEW_REFUSED: no se pudo delimitar el proyecto exacto.");
            var kind = input.Kind == "obj" ? DotnetCleanupFolderKind.RestoreObj : DotnetCleanupFolderKind.Bin;
            var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan, lifetime.Token);
            var marked = findings.Where(f => f.Kind == kind && f.FullPath == target &&
                f.ProjectPath == project && f.SearchRoot == project).ToArray();
            if (marked is not [var finding])
                return Refuse("REVIEW_REFUSED: el escáner no reconoció exactamente la carpeta del laboratorio.");
            var review = await scanner.PrepareProjectFolderRecycleAsync(plan, [finding], lifetime.Token);
            if (review is null || review.FullPath != target)
                return Refuse("REVIEW_REFUSED: no se comprobó la admisión de la carpeta (incluidos Git y política).");

            var neighbor = Path.Combine(input.Kind == "bin" ? run : project, "neighbor", "obj");
            Console.WriteLine($"RunId: {id}\nMarcada: {review.FullPath}\nVecino sin marcar: {neighbor}");
            Console.WriteLine($"BaselineSha256: {input.Digest}");
            if (record)
            {
                var calls = 0;
                var admitted = false;
                var result = await scanner.RecycleProjectFolderAsync(review, presented => ReferenceEquals(review, presented),
                    (captured, approve, _) =>
                    {
                        calls++;
                        admitted = captured.Path == target && approve();
                        // Deliberately do not report a receipt. Nothing has moved.
                        return Task.FromResult(new RecycleResult(RecycleStatus.Uncertain, "Recording transport only"));
                    });
                if (calls != 1 || !admitted || result.Status != ProjectFolderRecycleStatus.Indeterminate ||
                    input != await ReadKitAsync(id, record, "AdapterInput", lifetime.Token))
                    return Refuse("RECORDING_REFUSED: la admisión no se registró o cambió el inventario.");
                Console.WriteLine("RECORDED_ADMISSION_ONLY: sin operación de Windows.");
                return 0;
            }
            if (!recycle)
            {
                Console.WriteLine("REVIEW_READY_NO_ACTION: no se presentó ni se ejecutó una acción.");
                return 0;
            }

            if (!Environment.UserInteractive || Console.IsInputRedirected || Console.IsOutputRedirected)
                return Refuse("NO_INTERACTIVE_CONSENT: se requiere una consola interactiva del invitado.");
            if (input != await ReadKitAsync(id, false, "ClaimRecycle", lifetime.Token))
                return Refuse("REVIEW_REFUSED: cambió el inventario o la carpeta elegida.");

            // The real two-argument overload owns final policy checks and the Shell handoff.
            var outcome = await scanner.RecycleProjectFolderAsync(review,
                presented => ReferenceEquals(review, presented) && Confirm(presented, lifetime.Token));
            Console.WriteLine($"ADAPTER_RESULT: {outcome.Status}");
            if (outcome.ShellDetail is { } detail)
                Console.WriteLine(detail);
            return outcome.Status switch
            {
                ProjectFolderRecycleStatus.Recycled => 0,
                ProjectFolderRecycleStatus.NotHandedOff => 3,
                ProjectFolderRecycleStatus.RefusedOriginalVerified => 4,
                _ => 5
            };
        }
        catch (OperationCanceledException) { return Refuse("REFUSED: venció o se canceló la revisión."); }
        catch (Exception ex) { return Refuse($"REFUSED: {ex.Message}"); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static bool Confirm(ProjectFolderRecycleReview review, CancellationToken token)
    {
        Console.WriteLine($"\nSolo en el invitado desechable: {review.FullPath}");
        Console.WriteLine(review.ActionText);
        Console.WriteLine(review.WholeFolderText);
        Console.WriteLine(review.GitNotice);
        if (Console.KeyAvailable) // Refuse type-ahead rather than reusing input from before the review.
            return false;
        Console.WriteLine("No confirme avisos de Windows de eliminación definitiva, reemplazo o elevación.");
        Console.WriteLine("Para confirmar solo la Papelera, escriba PAPELERA y presione Entrar. Esc para rechazar.");
        var text = new StringBuilder(capacity: 8);
        while (!token.IsCancellationRequested)
        {
            if (!Console.KeyAvailable)
            {
                token.WaitHandle.WaitOne(50);
                continue;
            }
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Escape)
                return false;
            if (key.Key == ConsoleKey.Enter)
                return !token.IsCancellationRequested && text.ToString() == "PAPELERA";
            if (text.Length == 8 || key.KeyChar is < 'A' or > 'Z')
                return false;
            text.Append(key.KeyChar);
        }
        return false;
    }

    private static async Task<(string Kind, string Digest)> ReadKitAsync(string id, bool record, string phase, CancellationToken token)
    {
        var executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Kit,
            "-Mode", record ? "Control" : "Guest", "-Phase", phase, "-RunId", id })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("No se pudo ejecutar el kit.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync();
            throw;
        }
        if (child.ExitCode != 0)
            throw new InvalidOperationException((await error).Trim());
        var fields = (await output).Trim().Split(' ');
        return fields is [var kind, var digest] && kind is "bin" or "obj" &&
            digest.Length == 64 && digest.All(char.IsAsciiHexDigitUpper)
            ? (kind, digest) : throw new InvalidOperationException("Respuesta no válida del kit.");
    }

    private static int Refuse(string reason)
    {
        Console.Error.WriteLine(reason);
        return 1;
    }
}

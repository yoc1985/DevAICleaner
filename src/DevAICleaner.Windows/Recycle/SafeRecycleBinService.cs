namespace DevAICleaner.Windows.Recycle;

internal enum RecycleStatus { Recycled, Refused, Cancelled, Uncertain, AdmissionRefused }

internal readonly record struct RecycleResult(RecycleStatus Status, string Detail);

internal readonly record struct ProjectFolderRecycleTarget(string Path, Guid Volume, long PayloadBytes);

internal sealed partial class SafeRecycleBinService
{
    // The scanner owns scan provenance, current scope, policy and the .tmp restriction.
    // This adapter independently limits the native call to one ordinary local file.
    internal Task<RecycleResult> MoveToRecycleBinAsync(string path, Func<bool> approveAtPreDelete,
        CancellationToken cancellationToken) => RunInStaAsync(() =>
    {
        if (cancellationToken.IsCancellationRequested)
            return new(RecycleStatus.Cancelled, "Cancelado antes de iniciar la operación del Shell.");
        if (!TryResolveLocalFile(path, out string root, out Guid volume, out string refusal))
            return new(RecycleStatus.Refused, refusal);
        if (CheckRecycleQuota(path, root, volume) is { } rejected)
            return rejected;

        return InvokeShell(path, approveAtPreDelete, cancellationToken);
    });

    // Not an alternative to the file adapter. Only the dedicated scanner review supplies this
    // target and the final full-manifest admission callback. Each handoff repeats the check.
    internal Task<RecycleResult> MoveProjectFolderToRecycleBinAsync(ProjectFolderRecycleTarget target,
        Func<bool> approveAtPreDelete, CancellationToken cancellationToken) => RunInStaAsync(() =>
    {
        if (cancellationToken.IsCancellationRequested)
            return new(RecycleStatus.Cancelled, "Cancelado antes de iniciar la operación del Shell.");
        return CheckProjectFolder(target) ??
            InvokeShell(target.Path, approveAtPreDelete, cancellationToken, projectFolder: true);
    });

    internal static RecycleResult? CheckProjectFolder(ProjectFolderRecycleTarget target, long batchBytes = 0)
    {
        if (string.IsNullOrEmpty(target.Path) || Path.GetFileName(target.Path) is not ("bin" or "obj") ||
            target.PayloadBytes is <= 0 or > 6 * 2 * BytesPerMiB)
            return new(RecycleStatus.Refused, "La carpeta no tiene el nombre o tamaño de un destino de proyecto admitido.");
        if (!TryResolveLocalTarget(target.Path, directory: true, out string root, out Guid volume, out string refusal))
            return new(RecycleStatus.Refused, refusal);
        if (volume != target.Volume)
            return new(RecycleStatus.Refused, "El volumen no coincide con el de la carpeta revisada.");
        return CheckRecycleQuota(root, volume, () => Math.Max(batchBytes, target.PayloadBytes), "la carpeta");
    }

    private static async Task<RecycleResult> RunInStaAsync(Func<RecycleResult> operation)
    {
        var completion = new TaskCompletionSource<RecycleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(operation());
            }
            catch (Exception ex)
            {
                completion.SetResult(new(RecycleStatus.Uncertain, $"La operación no se pudo verificar (0x{ex.HResult:X8})."));
            }
        }) { IsBackground = true, Name = "DevAICleaner Recycle STA" };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var result = await completion.Task.ConfigureAwait(false);
        // No detached timeout or token on this wait. The batch cannot advance while Shell or its STA are alive.
        await Task.Run(thread.Join).ConfigureAwait(false);
        return result;
    }
}

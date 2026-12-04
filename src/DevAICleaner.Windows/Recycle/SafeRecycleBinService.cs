namespace DevAICleaner.Windows.Recycle;

internal enum RecycleStatus { Recycled, Refused, Cancelled, Uncertain, AdmissionRefused }

internal readonly record struct RecycleResult(RecycleStatus Status, string Detail);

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

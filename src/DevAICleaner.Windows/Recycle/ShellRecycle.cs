using System.Runtime.InteropServices;

namespace DevAICleaner.Windows.Recycle;

internal sealed partial class SafeRecycleBinService
{
    private const uint FofSilent = 0x0004;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofWantNukeWarning = 0x4000;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofxEarlyFailure = 0x00100000;
    internal const uint RecycleOperationFlags = FofSilent | FofAllowUndo | FofNoErrorUi | FofWantNukeWarning | FofxRecycleOnDelete;

    private const uint TsfDeleteRecycleIfPossible = 0x0080;
    private const uint SigdnFileSysPath = 0x80058000;
    private const int Abort = unchecked((int)0x80004004);
    private const int CopyEngineUserCancelled = unchecked((int)0x80270000);
    private const int Win32Cancelled = unchecked((int)0x800704C7);
    private static readonly Guid FileOperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid ShellItemInterface = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private static RecycleResult InvokeShell(string path, Func<bool> approveAtPreDelete, CancellationToken token,
        bool projectFolder = false)
    {
        var owner = new OwnedRecycleDialog();
        uint flags = projectFolder ? RecycleOperationFlags | FofxEarlyFailure : RecycleOperationFlags;
        IFileOperation? operation = null;
        IShellItem? source = null;
        uint cookie = 0;
        bool advised = false, performStarted = false;
        bool? aborted = null;
        int? performHr = null, abortQueryHr = null, unadviseHr = null;
        string? cleanupError = null;
        var sink = new RecycleProgressSink(projectFolder ? ApproveWithoutDialog : approveAtPreDelete, token,
            projectFolder ? MatchesFolderSource : null);
        RecycleResult outcome;

        try { outcome = Execute(); }
        catch (Exception ex)
        {
            outcome = new(performStarted ? RecycleStatus.Uncertain : RecycleStatus.Refused,
                $"No se pudo {(performStarted ? "verificar" : "iniciar")} la operación del Shell (0x{ex.HResult:X8}).");
        }
        finally
        {
            owner.Stop();
            if (advised)
            {
                try { unadviseHr = operation!.Unadvise(cookie); }
                catch (Exception ex) { unadviseHr = ex.HResult; }
            }
            Release(source);
            Release(operation);
            owner.Destroy();
            GC.KeepAlive(sink);
        }

        string detail = $"{outcome.Detail} [Flags=0x{flags:X8}; PreDelete={HexFlags(sink.PreDeleteFlags)}; " +
            $"Admission={sink.Admission}; PostDelete={HexFlags(sink.PostDeleteFlags)}; ItemHRESULT={Hex(sink.ItemHResult)}; " +
            $"Receipt={sink.HasRecycleReceipt}; WM_ENABLE(FALSE)={owner.DisableObserved}; WM_CLOSE={owner.CloseSource ?? "none"}; " +
            $"PerformHRESULT={Hex(performHr)}; AbortQueryHRESULT={Hex(abortQueryHr)}; Aborted={aborted?.ToString() ?? "unknown"}; " +
            $"OwnerCallbackError={Hex(owner.CallbackError)}; PostMessageError={Hex(owner.PostError)}; " +
            $"UnadviseHRESULT={Hex(unadviseHr)}; OwnerCleanup={owner.CleanupError ?? "none"}; ComCleanup={cleanupError ?? "none"}]";
        return new(outcome.Status, detail);

        RecycleResult Execute()
        {
            if (token.IsCancellationRequested)
                return new(RecycleStatus.Cancelled, "Cancelado antes de iniciar la operación del Shell.");

            var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
            operation = (IFileOperation)Activator.CreateInstance(type)!;
            owner.Create();
            int hr = operation.SetOwnerWindow(owner.Handle);
            if (hr != 0)
                return SetupFailed("SetOwnerWindow", hr);

            hr = operation.SetOperationFlags(flags);
            if (hr != 0)
                return SetupFailed("SetOperationFlags", hr);

            hr = SHCreateItemFromParsingName(path, 0, ShellItemInterface, out source);
            if (hr != 0 || source is null)
                return SetupFailed("SHCreateItemFromParsingName", hr);
            hr = source.GetDisplayName(SigdnFileSysPath, out string? shellPath);
            if (hr != 0 || !string.Equals(path, shellPath, StringComparison.Ordinal))
                return SetupFailed("IShellItem.GetDisplayName: ruta distinta o no verificable", hr);

            // This IFileOperation is private to one queued item and one sink, never a batch.
            hr = operation.Advise(sink, out cookie);
            if (hr != 0)
                return SetupFailed("Advise", hr);
            advised = true;
            hr = operation.DeleteItem(source, 0);
            if (hr != 0)
                return SetupFailed("DeleteItem (encolado)", hr);

            owner.Start();
            performStarted = true;
            performHr = operation.PerformOperations();
            owner.Stop();
            abortQueryHr = operation.GetAnyOperationsAborted(out bool shellAborted);
            if (abortQueryHr == 0)
                aborted = shellAborted;

            if (sink.UnexpectedNotification)
                return new(RecycleStatus.Uncertain, "El Shell devolvió notificaciones de reciclaje inesperadas.");
            if (sink.Admission == Admission.Cancelled && !sink.EverGranted && !sink.HasRecycleReceipt)
                return new(RecycleStatus.Cancelled, "Cancelado en la comprobación previa del Shell.");
            if (sink.Admission == Admission.Refused && !sink.EverGranted && !sink.HasRecycleReceipt)
                return new(RecycleStatus.AdmissionRefused, "Se rechazó la autorización previa de reciclaje.");

            if (!sink.HasRecycleReceipt && (IsNativeCancellation(performHr) ||
                (aborted == true && IsNativeCancellation(sink.ItemHResult))))
                return new(RecycleStatus.Cancelled, "El Shell confirmó la cancelación de la operación.");

            if (performHr == 0 && aborted == false && sink.Admission == Admission.Granted && sink.HasRecycleReceipt)
                return new(RecycleStatus.Recycled, "El Shell confirmó el traslado a la Papelera.");

            // A posted WM_CLOSE, a no-error return, a missing source or a missing receipt
            // do not establish that the operation was cancelled, intact, or recycled.
            return new(RecycleStatus.Uncertain, projectFolder ? "El Shell no confirmó el reciclaje de la carpeta." :
                "El Shell no confirmó el resultado de reciclaje para este archivo.");
        }

        bool MatchesFolderSource(nint item)
        {
            object? callbackItem = null;
            try
            {
                callbackItem = Marshal.GetTypedObjectForIUnknown(item, typeof(IShellItem));
                return callbackItem is IShellItem shellItem && shellItem.GetDisplayName(SigdnFileSysPath, out var actual) == 0 &&
                    string.Equals(path, actual, StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
            finally { Release(callbackItem); }
        }

        bool ApproveWithoutDialog() => !owner.DisableObserved && approveAtPreDelete() && !owner.DisableObserved;

        void Release(object? com)
        {
            if (com is null)
                return;
            try { Marshal.ReleaseComObject(com); }
            catch (Exception ex) { cleanupError = $"{cleanupError} 0x{ex.HResult:X8}".Trim(); }
        }
    }

    private static RecycleResult SetupFailed(string stage, int hr) =>
        new(RecycleStatus.Refused, $"No se inició el reciclaje: {stage} (0x{hr:X8}).");

    private static bool IsNativeCancellation(int? hr) => hr is CopyEngineUserCancelled or Win32Cancelled;
    private static string Hex(int? hr) => HexFlags(unchecked((uint?)hr));
    private static string HexFlags(uint? value) => value is { } number ? $"0x{number:X8}" : "none";

    private enum Admission { NotCalled, Granted, Refused, Cancelled }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RecycleProgressSink(Func<bool> approve, CancellationToken token,
        Func<nint, bool>? matchesFolderSource) : IFileOperationProgressSink
    {
        private readonly Thread sta = Thread.CurrentThread;
        internal uint? PreDeleteFlags { get; private set; }
        internal uint? PostDeleteFlags { get; private set; }
        internal int? ItemHResult { get; private set; }
        internal Admission Admission { get; private set; }
        internal bool EverGranted { get; private set; }
        internal bool HasRecycleReceipt { get; private set; }
        internal bool UnexpectedNotification { get; private set; }

        public int PreDeleteItem(uint flags, nint item)
        {
            if (Admission != Admission.NotCalled)
            {
                // Never ask again, even if the native caller repeats the callback.
                UnexpectedNotification = true;
                return Abort;
            }
            PreDeleteFlags = flags;
            Admission = Admission.Refused; // Includes reentry while the approval delegate is running.
            if (Thread.CurrentThread != sta || item == 0 || (flags & TsfDeleteRecycleIfPossible) == 0 ||
                matchesFolderSource is not null && !matchesFolderSource(item))
                return Abort;
            if (token.IsCancellationRequested)
            {
                Admission = Admission.Cancelled;
                return Abort;
            }
            try
            {
                if (!approve() || UnexpectedNotification)
                    return Abort;
            }
            catch (Exception)
            {
                return Abort;
            }
            if (token.IsCancellationRequested)
            {
                Admission = Admission.Cancelled;
                return Abort;
            }

            // The recycle bit means "if possible"; this grants only S_OK to this one
            // callback. It is not a permanent-delete authorization or a Bin receipt.
            EverGranted = true;
            Admission = Admission.Granted;
            return 0;
        }

        public int PostDeleteItem(uint flags, nint item, int result, nint recycledItem)
        {
            if (PostDeleteFlags is not null || Thread.CurrentThread != sta || item == 0 ||
                matchesFolderSource is not null && !matchesFolderSource(item))
            {
                UnexpectedNotification = true;
                return Abort;
            }
            PostDeleteFlags = flags;
            ItemHResult = result;
            HasRecycleReceipt = result >= 0 && recycledItem != 0 &&
                (matchesFolderSource is null || (flags & TsfDeleteRecycleIfPossible) != 0);
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, nint item, nint name) => UnexpectedOperation(Abort);
        public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => UnexpectedOperation(0);
        public int PreMoveItem(uint flags, nint item, nint destination, nint name) => UnexpectedOperation(Abort);
        public int PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created) => UnexpectedOperation(0);
        public int PreCopyItem(uint flags, nint item, nint destination, nint name) => UnexpectedOperation(Abort);
        public int PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created) => UnexpectedOperation(0);
        public int PreNewItem(uint flags, nint destination, nint name) => UnexpectedOperation(Abort);
        public int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created) =>
            UnexpectedOperation(0);
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;

        private int UnexpectedOperation(int result)
        {
            if (matchesFolderSource is not null)
                UnexpectedNotification = true;
            return result;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string path, nint bindContext, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(nint dialog);
        [PreserveSig] int SetProperties(nint properties);
        [PreserveSig] int SetOwnerWindow(nint hwnd);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(nint items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        [PreserveSig] int RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        [PreserveSig] int MoveItems(nint items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        [PreserveSig] int CopyItems(nint items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, nint sink);
        [PreserveSig] int DeleteItems(nint items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string templateName, nint sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint recycledItem);
        [PreserveSig] int PreNewItem(uint flags, nint destination, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint bindContext, in Guid handler, in Guid riid, out nint item);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint format, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem item, uint hint, out int order);
    }
}

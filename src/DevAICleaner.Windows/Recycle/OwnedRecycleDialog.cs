using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DevAICleaner.Windows.Recycle;

internal sealed partial class SafeRecycleBinService
{
    private sealed class OwnedRecycleDialog
    {
        private const uint WsPopup = 0x80000000;
        private const uint WsExNoActivate = 0x08000000;
        private const uint WmEnable = 0x000A;
        private const uint WmClose = 0x0010;
        private const uint WmTimer = 0x0113;
        private const uint GwOwner = 4;
        private const nuint SubclassId = 1;
        private const nuint TimerId = 1;

        // One owner on this dedicated STA. Keep the native thunk rooted even if teardown
        // of the subclass or HWND fails. WM_TIMER uses the same thunk, not a TIMERPROC.
        private static readonly SubclassProc Callback = OnMessage;
        [ThreadStatic] private static OwnedRecycleDialog? current;

        private readonly uint threadId = GetCurrentThreadId();
        private readonly StringBuilder className = new(32);
        private bool subclassInstalled;
        private bool timerStarted;
        private bool armed;

        internal nint Handle { get; private set; }
        internal bool DisableObserved { get; private set; }
        internal string? CloseSource { get; private set; }
        internal int? PostError { get; private set; }
        internal int? CallbackError { get; private set; }
        internal string? CleanupError { get; private set; }

        internal void Create()
        {
            // No WS_VISIBLE and no activation. Do NOT start WS_DISABLED: WM_ENABLE(FALSE)
            // only arrives on a state change when Shell disables its modal owner.
            Handle = CreateWindowExW(WsExNoActivate, "STATIC", "", WsPopup, 0, 0, 0, 0, 0, 0, 0, 0);
            if (Handle == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW");

            if (!SetWindowSubclass(Handle, Callback, SubclassId, 0))
                throw new InvalidOperationException("SetWindowSubclass no pudo instalar el control del diálogo.");
            subclassInstalled = true;
            current = this;
        }

        internal void Start()
        {
            if (SetTimer(Handle, TimerId, 50, 0) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTimer");
            timerStarted = armed = true;
        }

        private static nint OnMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint data)
        {
            if (current is { } owner && hwnd == owner.Handle && subclassId == SubclassId && owner.armed)
            {
                try
                {
                    if (message == WmEnable && wParam == 0)
                    {
                        owner.DisableObserved = true;
                        owner.TryCloseExactPopup("WM_ENABLE");
                    }
                    else if (message == WmTimer && wParam == TimerId)
                    {
                        owner.TryCloseExactPopup("WM_TIMER");
                        return 0;
                    }
                }
                catch (Exception ex)
                {
                    // Never let managed exceptions escape through a native window callback.
                    owner.CallbackError = ex.HResult;
                }
            }

            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        private void TryCloseExactPopup(string source)
        {
            if (CloseSource is not null || IsWindowEnabled(Handle))
                return;

            // It is routine for WM_ENABLE to arrive before the popup is discoverable.
            // Only inspect the exact owner's last active popup; never enumerate windows.
            nint popup = GetLastActivePopup(Handle);
            if (popup == 0 || popup == Handle || GetWindow(popup, GwOwner) != Handle ||
                GetWindowThreadProcessId(popup, out uint pid) != threadId || pid != (uint)Environment.ProcessId ||
                !IsWindowVisible(popup) || GetClassNameW(popup, className, className.Capacity) != 6 ||
                !string.Equals(className.ToString(), "#32770", StringComparison.Ordinal))
                return;

            if (PostMessageW(popup, WmClose, 0, 0))
                CloseSource = source;
            else
                PostError = Marshal.GetLastWin32Error();
        }

        internal void Stop()
        {
            armed = false;
            if (timerStarted)
            {
                if (!KillTimer(Handle, TimerId))
                    NoteCleanupError($"KillTimer (0x{Marshal.GetLastWin32Error():X8})");
                timerStarted = false;
            }
        }

        internal void Destroy()
        {
            Stop();
            if (subclassInstalled && !RemoveWindowSubclass(Handle, Callback, SubclassId))
                NoteCleanupError("RemoveWindowSubclass");
            if (Handle != 0 && !DestroyWindow(Handle))
                NoteCleanupError($"DestroyWindow (0x{Marshal.GetLastWin32Error():X8})");
            current = null;
        }

        private void NoteCleanupError(string error) =>
            CleanupError = CleanupError is null ? error : $"{CleanupError}, {error}";

        private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint owner, nint menu, nint instance, nint param);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern nuint SetTimer(nint hwnd, nuint id, uint delay, nint callback);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool KillTimer(nint hwnd, nuint id);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DestroyWindow(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern nint GetLastActivePopup(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern nint GetWindow(nint hwnd, uint command);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsWindowEnabled(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsWindowVisible(nint hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetClassNameW(nint hwnd, StringBuilder name, int capacity);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);
    }
}

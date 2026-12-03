using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using DevAICleaner.Mcp.Contracts.V1;
using Microsoft.Win32.SafeHandles;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed class WindowsAgentEndpoint(NamedPipeServerStream pipe, WindowsAgentEndpoint.TokenFacts owner)
    : IAgentEndpoint
{
    private const uint QueryProcess = 0x1000;
    private const uint Synchronize = 0x0010_0000;
    private const uint QueryToken = 0x0008;
    private const uint WaitTimeout = 258;
    private const uint Duplex = 3;
    private const uint FirstInstance = 0x0008_0000;
    private const uint Overlapped = 0x4000_0000;
    private const uint RejectRemoteClients = 8; // Remaining mode bits: byte-type, byte-read, blocking wait.

    internal static IAgentEndpoint Open() => Create(Limits.PipeName);

    // Not exposed through composition or input. Only the test assembly calls this with an owned unique name.
    internal static IAgentEndpoint Create(string name)
    {
        using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
        using var identity = WindowsIdentity.GetCurrent();
        using var self = OpenProcess(QueryProcess | Synchronize, false, (uint)Environment.ProcessId);
        var host = ReadToken(self);
        if (impersonated is not null || host is not { Elevated: false, Session: > 0 } ||
            identity.User != host.Sid || identity.Owner != host.Sid)
            throw new UnauthorizedAccessException();

        // .NET 10 CurrentUserOnly creates a full-control Allow ACE for WindowsIdentity.Owner and sets
        // that SID as owner. Its client verifies that object owner. Require Owner == primary TokenUser,
        // protect the DACL, and add no other ACE. Do not pass a null/default security descriptor.
        var security = new PipeSecurity();
        security.SetOwner(host.Sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(host.Sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pinned.AddrOfPinnedObject()
            };
            // Max one instance + first-instance flag. No handover, reconnect or conflict takeover.
            var handle = CreateNamedPipe($@"\\.\pipe\{name}", Duplex | FirstInstance | Overlapped, RejectRemoteClients,
                1, Limits.FrameBytes, Limits.FrameBytes, 0, ref attributes);
            try
            {
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                // .NET uses the supplied SafePipeHandle, binds it to the async I/O completion port,
                // and disposes it with the stream. If wrapping throws, retain ownership and close it here.
                return new WindowsAgentEndpoint(new(PipeDirection.InOut, isAsync: true, isConnected: false, handle), host);
            }
            catch { handle.Dispose(); throw; }
        }
        finally { pinned.Free(); }
    }

    public Stream Channel => pipe;
    public Task ConnectAsync(CancellationToken token) => pipe.WaitForConnectionAsync(token);
    public void Dispose() => pipe.Dispose();

    public IAgentPeer? Identify()
    {
        var handle = pipe.SafePipeHandle;
        var observedAt = DateTime.UtcNow.ToFileTimeUtc();
        if (!GetNamedPipeClientProcessId(handle, out var pid) || pid == 0 ||
            !GetNamedPipeClientSessionId(handle, out var session) || session != owner.Session)
            return null;

        var process = OpenProcess(QueryProcess | Synchronize, false, pid);
        var transferred = false;
        try
        {
            if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _) ||
                created <= 0 || created > observedAt || GetProcessId(process) != pid ||
                ReadImage(process) is not { } executable || !Matches(owner, session, ReadToken(process)))
                return null;
            var peer = new Peer(this, process, new(pid, executable), session);
            if (!peer.IsCurrent())
                return null;
            transferred = true;
            return peer;
        }
        finally { if (!transferred) process.Dispose(); }
    }

    // Called off the dispatcher, with no pending pipe read. Valid only on the owned OVERLAPPED handle.
    public bool IsQuiet() => PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, out var available, 0) && available == 0;

    internal sealed record TokenFacts(SecurityIdentifier Sid, uint Session, bool Elevated);

    internal static bool Matches(TokenFacts owner, uint pipeSession, TokenFacts? peer) =>
        !owner.Elevated && owner.Session != 0 && owner.Session == pipeSession &&
        peer is { Elevated: false } && peer.Session == pipeSession && owner.Sid == peer.Sid;

    private sealed class Peer(WindowsAgentEndpoint endpoint, SafeProcessHandle process, AgentPeer display, uint session)
        : IAgentPeer
    {
        public AgentPeer Display { get; } = display;

        public bool IsCurrent()
        {
            var handle = endpoint.PipeHandle;
            return WaitForSingleObject(process, 0) == WaitTimeout &&
                GetNamedPipeClientProcessId(handle, out var pid) && pid == Display.Pid &&
                GetNamedPipeClientSessionId(handle, out var liveSession) && liveSession == session &&
                Matches(endpoint.Owner, session, ReadToken(process)) &&
                string.Equals(ReadImage(process), Display.Executable, StringComparison.Ordinal) &&
                WaitForSingleObject(process, 0) == WaitTimeout;
        }

        public void Dispose() => process.Dispose();
    }

    private SafePipeHandle PipeHandle => pipe.SafePipeHandle;
    private TokenFacts Owner => owner;

    private static string? ReadImage(SafeProcessHandle process)
    {
        uint count = 32_768;
        var buffer = new StringBuilder((int)count);
        if (!QueryFullProcessImageName(process, 0, buffer, ref count) || count == 0 || count >= buffer.Capacity)
            return null;
        var image = buffer.ToString();
        return Path.IsPathFullyQualified(image) ? image : null;
    }

    private static TokenFacts? ReadToken(SafeProcessHandle process)
    {
        if (process.IsInvalid || !OpenProcessToken(process, QueryToken, out var token))
            return null;
        using (token)
        {
            const int tokenElevation = 20, tokenSession = 12, tokenUser = 1;
            if (!GetTokenNumber(token, tokenElevation, out var elevated, sizeof(uint), out var elevationBytes) ||
                elevationBytes != sizeof(uint) || elevated > 1 ||
                !GetTokenNumber(token, tokenSession, out var session, sizeof(uint), out var sessionBytes) ||
                sessionBytes != sizeof(uint) || GetTokenBuffer(token, tokenUser, 0, 0, out var length) ||
                Marshal.GetLastPInvokeError() != 122 || length < IntPtr.Size || length > 1024)
                return null;

            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetTokenBuffer(token, tokenUser, buffer, length, out var used) || used > length ||
                    used < IntPtr.Size)
                    return null;
                var sid = Marshal.ReadIntPtr(buffer);
                return sid == 0 ? null : new(new SecurityIdentifier(sid), session, elevated != 0);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint mode, uint instances,
        uint outSize, uint inSize, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle handle, nint buffer, uint size, nint read, out uint available,
        nint left);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, uint pid);
    [DllImport("kernel32.dll")]
    private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image,
        ref uint characters);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenNumber(SafeAccessTokenHandle token, int informationClass, out uint data,
        uint length, out uint returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenBuffer(SafeAccessTokenHandle token, int informationClass, nint data,
        uint length, out uint returned);
}

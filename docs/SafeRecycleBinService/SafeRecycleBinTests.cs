using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DevAICleaner.Windows.Recycle;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Xunit.Abstractions;

public class SafeRecycleBinTests(ITestOutputHelper output)
{
    private const uint FsctlSetSparse = 0x000900C4;
    private const uint ExpectedRecycleFlags = 0x00084444;
    private const long SparseLength = 10L * 1024 * 1024 * 1024 * 1024;
    private static readonly byte[] SparseHeader = Encoding.ASCII.GetBytes("INTACT_HEADER_CHECK");

    [Fact]
    public async Task MoveToRecycleBin_ValidLocalFile_CanBeRestoredToOriginalPath()
    {
        AssertRecycleFlags();
        var service = new SafeRecycleBinService();
        string folder = CreateFixtureDirectory();
        string path = Path.Combine(folder, $"fixture-{Guid.NewGuid():N}.tmp");
        string content = $"Synthetic recycle fixture: {Guid.NewGuid():N}";
        bool cleanupAllowed = true;
        try
        {
            await File.WriteAllTextAsync(path, content);
            AssertEmptyFixtureBin(path);
            int calls = 0;
            int callerThread = Environment.CurrentManagedThreadId;
            ApartmentState admissionApartment = ApartmentState.Unknown;
            int admissionThread = callerThread;
            cleanupAllowed = false;
            var result = await service.MoveToRecycleBinAsync(path, () =>
            {
                calls++;
                admissionApartment = Thread.CurrentThread.GetApartmentState();
                admissionThread = Environment.CurrentManagedThreadId;
                return true;
            }, CancellationToken.None);
            output.WriteLine($"{result.Status}: {result.Detail}; fixture={path}");
            Assert.Equal(RecycleStatus.Recycled, result.Status);
            Assert.Contains("Receipt=True", result.Detail);
            Assert.Contains("OwnerCleanup=none; ComCleanup=none", result.Detail);
            Assert.Equal(1, calls);
            Assert.NotEqual(callerThread, admissionThread);
            Assert.Equal(ApartmentState.STA, admissionApartment);
            Assert.False(File.Exists(path), "The fixture did not leave its original path.");

            await RestoreFromRecycleBinAsync(path);
            Assert.True(File.Exists(path), "The Recycle Bin entry did not return to its original path.");
            Assert.Equal(content, await File.ReadAllTextAsync(path));
            cleanupAllowed = true;
        }
        finally
        {
            if (cleanupAllowed)
            {
                File.Delete(path);
                Directory.Delete(folder);
            }
        }

        await VerifyAdmissionVetoAsync(service, throwing: false);
        await VerifyAdmissionVetoAsync(service, throwing: true);
    }

    [Fact]
    public Task MoveToRecycleBin_OversizedSparseFile_IsRejectedByPreflightAndRemainsIntact()
        => VerifyOversizedRejectionAsync(probeShell: false);

    [Fact]
    public Task MoveToRecycleBin_OversizedSparseFile_WithoutPreflight_IsCancelledByOwnedDialogAndRemainsIntact()
        => VerifyOversizedRejectionAsync(probeShell: true);

    private async Task VerifyOversizedRejectionAsync(bool probeShell)
    {
        AssertRecycleFlags();
        // Keep the experiment isolated even if a future regression calls the Shell.
        Assert.True(Environment.GetEnvironmentVariable("DEV_AICLEANER_RECYCLE_TEST_OVERSIZED") == "1",
            "Native quota probe requires explicit opt-in; no Shell operation was attempted.");
        string folder = CreateFixtureDirectory();
        string path = Path.Combine(folder, $"DevAICleaner_Oversized_{Guid.NewGuid():N}.bin");
        Task<RecycleResult>? completion = null;
        bool deadlineExpired = false;
        Exception? probeFailure = null;
        try
        {
            await CreateAndVerifySparseFixtureAsync(path);
            AssertEmptyFixtureBin(path);

            var service = new SafeRecycleBinService();
            var elapsed = Stopwatch.StartNew();
            int calls = 0;
            completion = probeShell
                ? service.ProbeShellWithoutPreflightAsync(path)
                : service.MoveToRecycleBinAsync(path, () => { calls++; return false; }, CancellationToken.None);
            RecycleResult? result = probeShell
                ? await SafeRecycleBinService.ObserveCompletionAsync(completion, TimeSpan.FromSeconds(5))
                : await completion;
            deadlineExpired = result is null;
            Assert.True(result is not null,
                $"No terminal Shell result after {elapsed.Elapsed.TotalSeconds:F2}s (test host PID {Environment.ProcessId}). " +
                $"A timeout does not cancel the operation. Fixture retained for inspection after host exit: {path}");
            var terminal = result.Value;
            string detail = terminal.Detail;
            output.WriteLine($"{terminal.Status}: {detail}; fixture={path}");
            if (probeShell)
            {
                Assert.Equal(RecycleStatus.Cancelled, terminal.Status);
                Assert.Contains("Flags=0x00084444", detail);
                Assert.Contains("WM_ENABLE(FALSE)=True", detail);
                Assert.True(detail.Contains("WM_CLOSE=WM_ENABLE;", StringComparison.Ordinal) ||
                    detail.Contains("WM_CLOSE=WM_TIMER;", StringComparison.Ordinal), detail);
                Assert.Contains("Aborted=True", detail);
                Assert.Contains("PerformHRESULT=0x80270000", detail);
                Assert.Contains("Receipt=False", detail);
                Assert.Contains("OwnerCleanup=none; ComCleanup=none", detail);
            }
            else
            {
                Assert.Equal(RecycleStatus.Refused, terminal.Status);
                Assert.Contains("0x80070070", detail);
                Assert.DoesNotContain("PreDelete=", detail);
                Assert.Equal(0, calls);
            }
            Assert.True(File.Exists(path), $"Fixture no longer exists at its physical path. {detail}");
            Assert.Equal(SparseLength, new FileInfo(path).Length);
            Assert.Equal(SparseHeader, await ReadHeaderAsync(path));

            if (!probeShell)
                await VerifyNoAdmissionBeforeShellAsync(service, path);
        }
        catch (Exception ex)
        {
            probeFailure = ex;
            throw;
        }
        finally
        {
            // The test runner must exit before the out-of-process harness can
            // inspect or clean up a fixture whose Shell operation is unresolved.
            if (!deadlineExpired && (completion is null || completion.IsCompletedSuccessfully &&
                completion.Result.Status != RecycleStatus.Uncertain))
            {
                try
                {
                    try
                    {
                        if (completion?.Result.Status == RecycleStatus.Recycled && !File.Exists(path))
                        {
                            await RestoreFromRecycleBinAsync(path);
                            Assert.Equal(SparseLength, new FileInfo(path).Length);
                            Assert.Equal(SparseHeader, await ReadHeaderAsync(path));
                        }

                        File.Delete(path);
                    }
                    finally
                    {
                        Directory.Delete(folder);
                    }
                }
                catch (Exception cleanupFailure) when (probeFailure is not null)
                {
                    throw new AggregateException("The quota probe and exact-fixture cleanup both failed.",
                        probeFailure, cleanupFailure);
                }
            }
        }
    }

    [Fact]
    public async Task SparseFixture_HasVerifiableHeaderAndBoundedDiskUse()
    {
        AssertRecycleFlags();
        string folder = CreateFixtureDirectory();
        string path = Path.Combine(folder, "sparse-preflight.tmp");
        try
        {
            await CreateAndVerifySparseFixtureAsync(path);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(folder);
        }
    }

    private void AssertRecycleFlags()
    {
        output.WriteLine($"Configured operation flags: 0x{SafeRecycleBinService.RecycleOperationFlags:X8}");
        Assert.Equal(ExpectedRecycleFlags, SafeRecycleBinService.RecycleOperationFlags);
    }

    private static void AssertEmptyFixtureBin(string path)
    {
        int hr = SafeRecycleBinService.QueryRecycleBin(Path.GetPathRoot(path)!, out long count);
        Assert.True(hr == 0 && count == 0,
            $"Expected an empty, queryable fixture Bin. Root={Path.GetPathRoot(path)}; HRESULT=0x{hr:X8}; count={count}.");
    }

    private async Task VerifyAdmissionVetoAsync(SafeRecycleBinService service, bool throwing)
    {
        string folder = CreateFixtureDirectory();
        string path = Path.Combine(folder, $"veto-{Guid.NewGuid():N}.tmp");
        string content = $"Synthetic veto fixture: {Guid.NewGuid():N}";
        bool cleanupAllowed = false;
        try
        {
            await File.WriteAllTextAsync(path, content);
            AssertEmptyFixtureBin(path);
            int calls = 0;
            var result = await service.MoveToRecycleBinAsync(path, () =>
            {
                calls++;
                if (throwing)
                    throw new InvalidOperationException("Synthetic caller exception.");
                return false;
            }, CancellationToken.None);
            output.WriteLine($"{result.Status} (throwing={throwing}): {result.Detail}; fixture={path}");
            Assert.Equal(RecycleStatus.AdmissionRefused, result.Status);
            Assert.Contains("Admission=Refused", result.Detail);
            Assert.Contains("Receipt=False", result.Detail);
            Assert.Equal(1, calls);
            Assert.Equal(content, await File.ReadAllTextAsync(path));
            cleanupAllowed = true;
        }
        finally
        {
            if (cleanupAllowed)
            {
                File.Delete(path);
                Directory.Delete(folder);
            }
        }
    }

    private static async Task VerifyNoAdmissionBeforeShellAsync(SafeRecycleBinService service, string path)
    {
        int calls = 0;
        bool Approve() { calls++; return false; }
        Assert.Equal(RecycleStatus.Cancelled,
            (await service.MoveToRecycleBinAsync(path, Approve, new CancellationToken(canceled: true))).Status);
        foreach (string invalid in new[] { Path.GetFileName(path), path + ":not-a-file", Path.GetDirectoryName(path)!, @"\\?\" + path })
        {
            var result = await service.MoveToRecycleBinAsync(invalid, Approve, CancellationToken.None);
            Assert.Equal(RecycleStatus.Refused, result.Status);
            Assert.DoesNotContain("PreDelete=", result.Detail);
        }
        Assert.Equal(0, calls);
    }

    private static async Task CreateAndVerifySparseFixtureAsync(string path)
    {
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat, ignoreCase: true);

        // Keep a synchronous handle for the synchronous DeviceIoControl call.
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (!DeviceIoControl(stream.SafeFileHandle, FsctlSetSparse,
                IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the fixture's sparse attribute.");
            }

            stream.Write(SparseHeader);
            stream.SetLength(SparseLength);
        }

        Assert.True(File.Exists(path));
        Assert.True((File.GetAttributes(path) & FileAttributes.SparseFile) != 0);
        Assert.Equal(SparseLength, new FileInfo(path).Length);
        uint low = GetCompressedFileSizeW(path, out uint high);
        int error = Marshal.GetLastWin32Error();
        if (low == uint.MaxValue && error != 0)
            throw new Win32Exception(error, "Could not measure the fixture's allocated size.");
        ulong allocatedBytes = ((ulong)high << 32) | low;
        Assert.True(allocatedBytes < 1024 * 1024, $"Unexpected fixture allocation: {allocatedBytes} bytes.");
        Assert.Equal(SparseHeader, await ReadHeaderAsync(path));
    }

    private static async Task<byte[]> ReadHeaderAsync(string path)
    {
        var header = new byte[SparseHeader.Length];
        await using var stream = File.OpenRead(path);
        await stream.ReadExactlyAsync(header);
        return header;
    }

    private static string CreateFixtureDirectory()
    {
        string? isolatedRoot = Environment.GetEnvironmentVariable("DEV_AICLEANER_RECYCLE_TEST_ROOT");
        string tempPath = Path.GetFullPath(Path.GetTempPath());
        if (string.IsNullOrEmpty(isolatedRoot) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(tempPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(isolatedRoot)), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(tempPath) || (File.GetAttributes(tempPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Set DEV_AICLEANER_RECYCLE_TEST_ROOT and TEMP/TMP to the same existing isolated local directory.");
        }

        return Directory.CreateTempSubdirectory("dac-recycle-").FullName;
    }

    private static Task RestoreFromRecycleBinAsync(string path)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                RestoreFromRecycleBin(path);
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void RestoreFromRecycleBin(string path)
    {
        string name = Path.GetFileName(path);
        string directory = Path.GetDirectoryName(path)!;
        Type type = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic bin = shell.NameSpace(10);
            try
            {
                var elapsed = Stopwatch.StartNew();
                bool invoked = false;
                while (elapsed.Elapsed < TimeSpan.FromSeconds(10))
                {
                    if (invoked && File.Exists(path))
                        return;
                    if (!invoked)
                        invoked = TryInvokeRestore(bin, name, directory, path);
                    Thread.Sleep(100);
                }

                throw new InvalidOperationException(invoked
                    ? "The Shell restore verb did not recreate the fixture at its original path."
                    : "No Recycle Bin entry matched the fixture name and original directory.");
            }
            finally
            {
                Marshal.ReleaseComObject((object)bin);
            }
        }
        finally
        {
            Marshal.ReleaseComObject((object)shell);
        }
    }

    private static bool TryInvokeRestore(dynamic bin, string name, string directory, string path)
    {
        dynamic items = bin.Items();
        try
        {
            for (int i = 0; i < (int)items.Count; i++)
            {
                dynamic item = items.Item(i);
                if (item is null)
                    continue;
                try
                {
                    string? displayName = item.Name as string;
                    if (!string.Equals(displayName, name, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(displayName, Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase))
                        continue;
                    string? originalDirectory = item.ExtendedProperty("System.Recycle.DeletedFrom") as string;
                    if (!string.Equals(originalDirectory, directory, StringComparison.OrdinalIgnoreCase))
                        continue;

                    Assert.False(File.Exists(path), "The restore target unexpectedly exists; refusing to overwrite it.");
                    item.InvokeVerb("undelete");
                    return true;
                }
                finally
                {
                    Marshal.ReleaseComObject((object)item);
                }
            }

            return false;
        }
        finally
        {
            Marshal.ReleaseComObject((object)items);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint controlCode,
        IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);
}

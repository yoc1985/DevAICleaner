using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace DevAICleaner.Windows.Recycle;

internal sealed partial class SafeRecycleBinService
{
    private const long BytesPerMiB = 1024L * 1024L;
    private const string VolumeSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume";
    private const int QuotaRejected = unchecked((int)0x80070070);

    private static bool TryResolveLocalFile(string path, out string root, out Guid volume, out string refusal) =>
        TryResolveLocalTarget(path, directory: false, out root, out volume, out refusal);

    private static bool TryResolveLocalTarget(string path, bool directory, out string root, out Guid volume, out string refusal)
    {
        root = string.Empty;
        volume = default;
        refusal = directory ? "Solo se admiten rutas canónicas de carpetas en NTFS local fijo." :
            "Solo se admiten rutas canónicas de archivos individuales en NTFS local fijo.";
        try
        {
            // Extended/long Shell paths are not part of this qualified adapter.
            if (string.IsNullOrEmpty(path) || path.Length is < 4 or >= 260 || path[1] != ':' || path[2] != '\\' ||
                !char.IsAsciiLetter(path[0]) || !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal))
                return false;

            var parts = path[3..].Split('\\');
            foreach (string part in parts)
            {
                if (part.Length == 0 || part[^1] is ' ' or '.' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return false;
                string stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
                if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                    (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³')))
                    return false;
            }

            root = path[..3];
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return false;

            string current = root;
            FileAttributes attributes = File.GetAttributes(current);
            for (int i = 0; i <= parts.Length; i++)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    ((attributes & FileAttributes.Directory) != 0) != (directory || i < parts.Length))
                    return false;
                if (i < parts.Length)
                {
                    current = Path.Combine(current, parts[i]);
                    attributes = File.GetAttributes(current);
                }
            }

            // Reject mounted volumes under the drive root and aliases without a real volume mount.
            var mountPoint = new StringBuilder(Math.Max(260, path.Length + 2));
            if (!GetVolumePathNameW(path, mountPoint, (uint)mountPoint.Capacity))
            {
                refusal = $"No se pudo resolver el volumen de{(directory ? " la carpeta" : "l archivo")} (0x{Marshal.GetHRForLastWin32Error():X8}).";
                return false;
            }
            if (!string.Equals(root, mountPoint.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;

            var volumeName = new StringBuilder(50);
            if (!GetVolumeNameForVolumeMountPointW(root, volumeName, (uint)volumeName.Capacity))
            {
                refusal = $"No se pudo identificar el volumen (0x{Marshal.GetHRForLastWin32Error():X8}).";
                return false;
            }

            const string prefix = @"\\?\Volume";
            string volumePath = volumeName.ToString();
            return volumePath.Length == prefix.Length + 39 && volumePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                volumePath[^1] == '\\' && Guid.TryParseExact(volumePath.AsSpan(prefix.Length, 38), "B", out volume);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            refusal = $"No se pudo verificar {(directory ? "la carpeta" : "el archivo")} o su volumen (0x{ex.HResult:X8}).";
            return false;
        }
    }

    private static RecycleResult? CheckRecycleQuota(string path, string root, Guid volume) =>
        CheckRecycleQuota(root, volume, () => new FileInfo(path).Length, "el archivo");

    private static RecycleResult? CheckRecycleQuota(string root, Guid volume, Func<long> payloadBytes, string target)
    {
        static RecycleResult Refused(string detail) => new(RecycleStatus.Refused, detail);
        try
        {
            using RegistryKey? settings = Registry.CurrentUser.OpenSubKey($@"{VolumeSettingsPath}\{volume:B}", writable: false);
            if (settings is null || !TryReadDword(settings, "NukeOnDelete", out uint nuke))
                return Refused("No se pudo leer la configuración de reciclaje del volumen.");
            if (nuke == 1)
                return Refused("La Papelera está desactivada para este volumen.");
            if (nuke != 0 || !TryReadDword(settings, "MaxCapacity", out uint maxMiB) || maxMiB is 0 or uint.MaxValue)
                return Refused("No se pudo verificar la capacidad de la Papelera del volumen.");
            long capacity = maxMiB * BytesPerMiB;

            // Contents are not a guarantee of Shell admission, nor a reservation against concurrent use.
            int hr = QueryRecycleBin(root, out _, out long usedBytes);
            if (hr != 0 || usedBytes < 0)
                return Refused($"No se pudo consultar la Papelera del volumen (0x{hr:X8}).");

            long length = payloadBytes();
            if (length > capacity || usedBytes > capacity - length)
                return Refused($"El elemento excede la capacidad disponible de la Papelera (0x{QuotaRejected:X8}).");

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return Refused($"No se pudo comprobar la capacidad de la Papelera para {target} (0x{ex.HResult:X8}).");
        }
    }

    private static bool TryReadDword(RegistryKey key, string name, out uint value)
    {
        value = 0;
        if (key.GetValue(name) is not int signed || key.GetValueKind(name) != RegistryValueKind.DWord)
            return false;
        value = unchecked((uint)signed);
        return true;
    }

    private static int QueryRecycleBin(string root, out long itemCount, out long usedBytes)
    {
        // The Windows SDK packs shellapi.h structures to one byte on 32-bit Windows.
        if (!Environment.Is64BitProcess)
        {
            var info = new RecycleBinInfo32 { Size = (uint)Marshal.SizeOf<RecycleBinInfo32>() };
            int hr = SHQueryRecycleBin32(root, ref info);
            itemCount = info.ItemCount;
            usedBytes = info.TotalBytes;
            return hr;
        }

        var nativeInfo = new RecycleBinInfo64 { Size = (uint)Marshal.SizeOf<RecycleBinInfo64>() };
        int result = SHQueryRecycleBin64(root, ref nativeInfo);
        itemCount = nativeInfo.ItemCount;
        usedBytes = nativeInfo.TotalBytes;
        return result;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct RecycleBinInfo32
    {
        public uint Size;
        public long TotalBytes;
        public long ItemCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo64
    {
        public uint Size;
        public long TotalBytes;
        public long ItemCount;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string filePath, StringBuilder volumePath, uint capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, uint capacity);

    [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBin32(string root, ref RecycleBinInfo32 info);

    [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBin64(string root, ref RecycleBinInfo64 info);
}

using Microsoft.Win32;
using System.Runtime.InteropServices;
using SpaceSweeper.Core.Models;

namespace SpaceSweeper.Core.Services;

/// <summary>Перечисление используемых томов и определение типа носителя.</summary>
public static class DriveService
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string lpDirectoryName, out ulong freeBytesAvailable,
        out ulong totalBytes, out ulong totalFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string rootPathName, System.Text.StringBuilder? volumeNameBuffer,
        int volumeNameSize, out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        System.Text.StringBuilder? fileSystemNameBuffer, int fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer,
        uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;

    public static IReadOnlyList<DriveVolume> EnumerateVolumes()
    {
        var result = new List<DriveVolume>();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return result;
        }

        foreach (DriveInfo drive in drives)
        {
            DriveType type = drive.DriveType;
            if (type == DriveType.NoRootDirectory || type == DriveType.Unknown)
                continue;

            var volume = new DriveVolume
            {
                Root = drive.Name,
                IsSystem = string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase),
                Media = type switch
                {
                    DriveType.Removable => DriveMediaKind.Removable,
                    DriveType.CDRom => DriveMediaKind.Optical,
                    DriveType.Network => DriveMediaKind.Network,
                    _ => DriveMediaKind.Unknown
                },
                IsReady = false
            };

            try
            {
                if (drive.IsReady)
                {
                    volume.IsReady = true;
                    volume.Label = drive.VolumeLabel ?? string.Empty;
                    volume.FileSystem = drive.DriveFormat ?? string.Empty;
                    volume.TotalBytes = drive.TotalSize;
                    volume.FreeBytes = drive.TotalFreeSpace;
                    if (type == DriveType.Fixed)
                        volume.Media = ProbeMedia(drive.Name);
                }
                else if (type == DriveType.Fixed)
                {
                    // Том без метки/не готов к чтению — пробуем получить размер через API.
                    if (GetDiskFreeSpaceEx(drive.Name, out _, out ulong total, out ulong free))
                    {
                        volume.TotalBytes = (long)total;
                        volume.FreeBytes = (long)free;
                        volume.Media = ProbeMedia(drive.Name);
                        volume.Label = ReadLabel(drive.Name);
                        volume.FileSystem = ReadFileSystem(drive.Name);
                    }
                }
            }
            catch
            {
                // Диск может исчезнуть между вызовами — просто пропускаем сведения.
            }

            // Съёмные диски без носителя не показываем в списке используемых.
            if (type == DriveType.Removable && !volume.IsReady && volume.TotalBytes == 0)
                continue;

            // Сетевые тома не сканируем: обход по сети может висеть минутами.
            if (type == DriveType.Network && !volume.IsReady)
                continue;

            result.Add(volume);
        }

        return result.OrderBy(v => v.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string ReadLabel(string root)
    {
        try
        {
            var sb = new System.Text.StringBuilder(261);
            if (GetVolumeInformation(root, sb, sb.Capacity, out _, out _, out _, null, 0))
                return sb.ToString();
        }
        catch { }
        return string.Empty;
    }

    private static string ReadFileSystem(string root)
    {
        try
        {
            var sb = new System.Text.StringBuilder(261);
            if (GetVolumeInformation(root, null, 0, out _, out _, out _, sb, sb.Capacity))
                return sb.ToString();
        }
        catch { }
        return string.Empty;
    }

    /// <summary>Определяет SSD/HDD через запрос свойств устройства хранения.</summary>
    private static DriveMediaKind ProbeMedia(string root)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            string device = @"\\.\" + root.TrimEnd('\\');
            handle = CreateFile(device, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return DriveMediaKind.Unknown;

            // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceSeekPenaltyProperty (7), QueryType = 0
            int querySize = 12;
            IntPtr query = Marshal.AllocHGlobal(querySize);
            IntPtr output = Marshal.AllocHGlobal(64);
            try
            {
                for (int i = 0; i < querySize; i++) Marshal.WriteByte(query, i, 0);
                Marshal.WriteInt32(query, 0, 7); // seek penalty
                Marshal.WriteInt32(query, 4, 0); // PropertyStandardQuery
                if (DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, query, (uint)querySize, output, 64,
                        out uint returned, IntPtr.Zero) && returned >= 5)
                {
                    // STORAGE_DEVICE_SEEK_PENALTY_DESCRIPTOR: Version(4) + Size(4) + IncursSeekPenalty(1)
                    byte seekPenalty = Marshal.ReadByte(output, 8);
                    return seekPenalty == 0 ? DriveMediaKind.Ssd : DriveMediaKind.Hdd;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(query);
                Marshal.FreeHGlobal(output);
            }
        }
        catch
        {
        }
        finally
        {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1)) CloseHandle(handle);
        }
        return DriveMediaKind.Unknown;
    }

    public static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string? GetUserShellFolder(string name)
    {
        try
        {
            return Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders")
                ?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }
}

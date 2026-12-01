using System.Runtime.InteropServices;

namespace SpaceSweeper.Core.Services;

/// <summary>Размер корзины через Shell API (без удаления содержимого).</summary>
public static class RecycleBinInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    public static (long Size, long Count) GetSize()
    {
        long size = 0;
        long count = 0;

        try
        {
            DriveInfo[] drives = DriveInfo.GetDrives();
            foreach (DriveInfo drive in drives)
            {
                if (!drive.IsReady || drive.DriveType == DriveType.Network) continue;

                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                if (SHQueryRecycleBin(drive.Name, ref info) == 0)
                {
                    size += info.i64Size;
                    count += info.i64NumItems;
                }
            }
        }
        catch { }

        return (size, count);
    }

    public static bool Empty()
    {
        try
        {
            return SHEmptyRecycleBin(IntPtr.Zero, null,
                SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND) == 0;
        }
        catch
        {
            return false;
        }
    }
}

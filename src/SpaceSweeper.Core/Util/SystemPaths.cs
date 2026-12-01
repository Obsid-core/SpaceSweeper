namespace SpaceSweeper.Core.Util;

/// <summary>Системные пути, которые не показываются в карте места и не участвуют в очистке.</summary>
public static class SystemPaths
{
    private static readonly Lazy<string[]> LazyProtected = new(BuildProtected);
    private static readonly Lazy<string[]> LazyCleanable = new(BuildCleanable);

    public static IReadOnlyList<string> All => LazyProtected.Value;

    /// <summary>Имена, которые пропускаются на любом уровне вложенности.</summary>
    public static readonly HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System Volume Information",
        "$Recycle.Bin",
        "$WinREAgent",
        "$SysReset",
        "$Windows.~BT",
        "$Windows.~WS",
        "Config.Msi",
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "DumpStack.log",
        "DumpStack.log.tmp",
        "desktop.ini"
    };

    internal static bool IsPagingOrHibernationFile(string name) =>
        name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase);

    private static string[] BuildProtected()
    {
        string windir = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string systemDrive = Paths.Normalize(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        string programFiles = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string programFilesX86 = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        var list = new List<string>
        {
            windir,
            Paths.Combine(windir, "System32"),
            Paths.Combine(windir, "SysWOW64"),
            Paths.Combine(windir, "WinSxS"),
            Paths.Combine(windir, "servicing"),
            Paths.Combine(windir, "assembly"),
            Paths.Combine(windir, "Boot"),
            Paths.Combine(windir, "Fonts"),
            Paths.Combine(windir, "Inf"),
            Paths.Combine(windir, "DriverStore"),
            Paths.Combine(windir, "SystemResources"),
            Paths.Combine(windir, "assembly"),
            Paths.Combine(programFiles, "WindowsApps"),
            Paths.Combine(programFiles, "Windows Defender"),
            Paths.Combine(programFilesX86, "Windows Defender"),
            Paths.Combine(systemDrive, "$Recycle.Bin"),
            Paths.Combine(systemDrive, "System Volume Information"),
            Paths.Combine(systemDrive, "Recovery"),
            Paths.Combine(systemDrive, "$WinREAgent"),
            Paths.Combine(systemDrive, "$SysReset"),
            Paths.Combine(systemDrive, "$Windows.~BT"),
            Paths.Combine(systemDrive, "$Windows.~WS"),
            Paths.Combine(systemDrive, "Boot"),
            Paths.Combine(systemDrive, "PerfLogs"),
            Paths.Combine(systemDrive, "Config.Msi")
        };

        var result = new List<string>(list.Count);
        foreach (string item in list)
        {
            string normalized = Paths.Normalize(item);
            if (normalized.Length > 0) result.Add(normalized);
        }

        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Путь входит в защищённую системную область.</summary>
    public static bool IsProtected(string path)
    {
        string normalized = Paths.Normalize(path);
        if (normalized.Length == 0) return false;

        foreach (string root in LazyProtected.Value)
        {
            if (normalized.Equals(root, StringComparison.Ordinal)) return true;
            if (normalized.StartsWith(root + "\\", StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static string[] BuildCleanable()
    {
        string windir = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string[] names = ["temp", @"softwaredistribution\download", "logs", "prefetch",
            "minidump", "panther", "systemtemp", "livekernelreports"];
        return names.Select(name => Paths.Combine(windir, name)).ToArray();
    }

    /// <summary>Путь защищённый, но это кэш или журнал, который чистить разрешено.</summary>
    public static bool IsCleanableCache(string path)
    {
        string normalized = Paths.Normalize(path);
        foreach (string allowed in LazyCleanable.Value)
        {
            if (Paths.IsUnderNormalized(normalized, allowed)) return true;
        }

        return false;
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

/// <summary>
/// Измеряет объём в местах очистки. Для «файловых» категорий (старые загрузки,
/// большие файлы, дубликаты) создаёт отдельные цели по каждому найденному файлу,
/// чтобы пользователь видел точный список до удаления.
/// </summary>
public sealed class CleanupMeasurer
{
    private volatile bool _cancel;
    private readonly AppSettings? _settings;

    public CleanupMeasurer(AppSettings? settings = null) => _settings = settings;

    public void Cancel() => _cancel = true;

    public async Task MeasureAllAsync(IEnumerable<CleanupCategory> categories, CancellationToken token = default)
    {
        _cancel = false;
        var tasks = new List<Task>();

        foreach (CleanupCategory category in categories)
        {
            tasks.Add(Task.Run(() =>
            {
                foreach (CleanupTarget target in category.Targets.ToList())
                {
                    if (_cancel || token.IsCancellationRequested) return;
                    MeasureTarget(target, category, token);
                }
            }, token));
        }

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    public void MeasureTarget(CleanupTarget target) => MeasureTarget(target, null);

    private void MeasureTarget(CleanupTarget target, CleanupCategory? category, CancellationToken token = default)
    {
        switch (target.Path)
        {
            case "::recyclebin":
                (long rbSize, long rbCount) = RecycleBinInfo.GetSize();
                target.Size = rbSize;
                target.ItemCount = rbCount;
                target.Exists = rbSize > 0 || rbCount > 0;
                return;

            case "::restorepoints":
                (long rpSize, long rpCount, string rpNote) = ShadowStorage.Measure();
                target.Size = rpSize;
                target.ItemCount = rpCount;
                target.Exists = true;
                target.Note = rpNote;
                return;

            case "::hibernation":
                (long hibSize, string hibNote) = HibernationFile.Measure();
                target.Size = hibSize;
                target.ItemCount = hibSize > 0 ? 1 : 0;
                target.Exists = true;
                target.Note = hibNote;
                return;

            case "::winsxs":
                target.Size = 0;
                target.ItemCount = 0;
                target.Exists = true;
                target.Note = "Очистка выполняется системной командой DISM и требует прав администратора";
                return;

            case "::olddownloads":
                MeasureOldDownloads(target);
                return;

            case "::largefiles":
                token.ThrowIfCancellationRequested();
                var catalog = new AppCatalog();
                catalog.Build();
                MeasureLargeFiles(target, SafeFixedDrives(), catalog.Games.Select(game => game.InstallPath), token: token);
                return;

            case "::duplicates":
                MeasureDuplicates(target, category);
                return;
        }

        if (target.Path.StartsWith("::", StringComparison.Ordinal))
        {
            target.Size = 0;
            target.ItemCount = 0;
            target.Exists = false;
            return;
        }

        if (IsExcluded(target.Path) || CleanupEngine.IsBlockedPath(target.Path))
        {
            target.Size = 0;
            target.ItemCount = 0;
            target.Exists = false;
            return;
        }

        if (Directory.Exists(target.Path))
        {
            (long size, long count) = MeasureDirectory(target.Path, token, path => IsExcluded(path) || CleanupEngine.IsBlockedPath(path));
            target.Size = size;
            target.ItemCount = count;
            target.Exists = true;
            target.IsAccessible = size > 0 || count > 0;
        }
        else if (File.Exists(target.Path))
        {
            try
            {
                var info = new FileInfo(target.Path);
                target.Size = info.Length;
                target.ItemCount = 1;
                target.Exists = true;
            }
            catch
            {
                target.Exists = false;
                target.IsAccessible = false;
            }
        }
        else
        {
            target.Exists = false;
            target.Size = 0;
            target.ItemCount = 0;
        }
    }

    /// <summary>Файлы старше 30 дней в папке «Загрузки» становятся отдельными целями.</summary>
    internal void MeasureOldDownloads(CleanupTarget target) => MeasureOldDownloads(target, ResolveDownloadsFolder());

    /// <summary>
    /// Измерение старых загрузок в явно заданной папке. Отдельная перегрузка нужна,
    /// чтобы тест работал на временном каталоге и не трогал реальные «Загрузки».
    /// </summary>
    internal void MeasureOldDownloads(CleanupTarget target, string folder)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var files = new List<(string Path, long Size, DateTime Modified)>();

        if (string.IsNullOrWhiteSpace(folder) || IsExcluded(folder) || !Directory.Exists(folder))
        {
            target.Exists = false;
            target.Size = 0;
            target.ItemCount = 0;
            target.FilePaths.Clear();
            target.FileSizes.Clear();
            target.Note = "Папка «Загрузки» не найдена";
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(Paths.ToLong(folder)))
            {
                if (_cancel) break;
                try
                {
                    var info = new FileInfo(Paths.ToLong(file));
                    if (!info.Exists || info.LastWriteTimeUtc >= cutoff || !IsFileCandidate(info)) continue;

                    // Длинный путь приходит с префиксом \\?\: оболочка его не примет при
                    // перемещении в корзину, поэтому храним обычный вид.
                    files.Add((Paths.WithoutLongPrefix(file), info.Length, info.LastWriteTimeUtc));
                }
                catch { }
            }
        }
        catch { }

        ReplaceWithFiles(target, files);
        target.Note = files.Count > 0
            ? $"Папка: {folder}, файлов старше 30 дней: {files.Count}"
            : $"Папка: {folder}, старых файлов нет";
    }

    private bool IsExcluded(string path) => _settings?.IsExcluded(path) == true;

    private bool IsFileCandidate(FileInfo file) =>
        !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        !SystemPaths.IsPagingOrHibernationFile(file.Name) &&
        !IsExcluded(file.FullName);

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>
    /// Реальная папка «Загрузки». Раньше измерение шло по литеральному маркеру
    /// «::olddownloads», которого нет на диске, поэтому категория всегда была пустой.
    /// </summary>
    internal static string ResolveDownloadsFolder()
    {
        try
        {
            Guid id = FolderIdDownloads;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr buffer) == 0 && buffer != IntPtr.Zero)
            {
                try
                {
                    string? known = Marshal.PtrToStringUni(buffer);
                    if (!string.IsNullOrWhiteSpace(known)) return known;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(buffer);
                }
            }
        }
        catch { }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile)) return string.Empty;

        foreach (string name in new[] { "Downloads", "Загрузки" })
        {
            string candidate = Path.Combine(profile, name);
            if (Directory.Exists(candidate)) return candidate;
        }

        return Path.Combine(profile, "Downloads");
    }

    /// <summary>Файлы больше 1 ГБ на локальных дисках (без системных каталогов).</summary>
    internal void MeasureLargeFiles(CleanupTarget target, IEnumerable<string> roots, IEnumerable<string> installedGamePaths,
        long minimumSize = 1024L * 1024 * 1024, CancellationToken token = default)
    {
        const int maxItems = 400;

        var found = new List<(string Path, long Size, DateTime Modified)>();
        var stack = new Stack<(string Dir, int Depth)>();
        var gameDirectories = installedGamePaths.Select(NormalizeDirectory)
            .Where(path => path.Length > 3 && Path.IsPathFullyQualified(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string root in roots) stack.Push((root, 0));

        int scanned = 0;
        while (stack.Count > 0 && !_cancel && found.Count < maxItems)
        {
            token.ThrowIfCancellationRequested();
            (string dir, int depth) = stack.Pop();
            if (IsGameDirectory(dir) || IsExcluded(dir)) continue;

            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(Paths.ToLong(dir)).GetFileSystemInfos("*", Enumeration); }
            catch { continue; }

            foreach (FileSystemInfo entry in entries)
            {
                if (_cancel || found.Count >= maxItems) break;
                token.ThrowIfCancellationRequested();
                try
                {
                    if (entry is DirectoryInfo sub)
                    {
                        if (depth >= 8) continue;
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (SystemPaths.IsProtected(Paths.WithoutLongPrefix(sub.FullName))) continue;
                        stack.Push((sub.FullName, depth + 1));
                        continue;
                    }

                    if (entry is not FileInfo info) continue;

                    scanned++;
                    if (!IsFileCandidate(info) || info.Length < minimumSize) continue;
                    if (SystemPaths.IsProtected(Paths.WithoutLongPrefix(entry.FullName))) continue;
                    found.Add((entry.FullName, info.Length, info.LastWriteTimeUtc));
                }
                catch { }
            }
        }

        ReplaceWithFiles(target, found);
        target.Note = $"Просмотрено файлов: {scanned:N0}, найдено крупных: {found.Count}. Игровые папки исключены.";

        bool IsGameDirectory(string path)
        {
            string normalized = NormalizeDirectory(path);
            return gameDirectories.Contains(normalized) || GameDirectoryMarkers.Any(marker =>
                normalized.AsSpan().EndsWith(marker.AsSpan(0, marker.Length - 1), StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(marker, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static readonly string[] GameDirectoryMarkers = AppCatalog.LauncherFolderMarkers
        .Select(marker => marker.TrimEnd('\\') + "\\").ToArray();

    private static string NormalizeDirectory(string path) =>
        Paths.TrimTrailingSlash(path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path).Replace('/', '\\');

    /// <summary>Дубликаты по содержимому: одинаковый размер, затем хеш начала файла, затем полный хеш.</summary>
    private void MeasureDuplicates(CleanupTarget target, CleanupCategory? category)
    {
        const long minSize = 4L * 1024 * 1024; // мельче 4 МБ не рассматриваем
        const int maxFiles = 20_000;

        var candidates = new List<FileInfo>();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (string folder in new[]
                 {
                     Path.Combine(profile, "Downloads"),
                     Path.Combine(profile, "Documents"),
                     Path.Combine(profile, "Pictures"),
                     Path.Combine(profile, "Videos"),
                     Path.Combine(profile, "Music"),
                     Path.Combine(profile, "Desktop")
                 })
        {
            if (IsExcluded(folder) || !Directory.Exists(folder)) continue;

            var stack = new Stack<string>();
            stack.Push(folder);

            while (stack.Count > 0 && candidates.Count < maxFiles && !_cancel)
            {
                string dir = stack.Pop();

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch { continue; }

                foreach (string file in files)
                {
                    if (candidates.Count >= maxFiles || _cancel) break;
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length < minSize || !IsFileCandidate(info)) continue;
                        candidates.Add(info);
                    }
                    catch { }
                }

                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(dir); }
                catch { continue; }

                foreach (string sub in dirs)
                {
                    try
                    {
                        if (IsExcluded(sub) || new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        stack.Push(sub);
                    }
                    catch { }
                }
            }
        }

        // Группируем по размеру: полный хеш считаем только внутри групп.
        var duplicates = new List<(string Path, long Size, DateTime Modified)>();

        foreach (var group in candidates.GroupBy(f => f.Length).Where(g => g.Count() > 1))
        {
            if (_cancel) break;

            var byHead = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            foreach (FileInfo file in group)
            {
                string? head = HeadHash(file.FullName);
                if (head is null) continue;
                if (!byHead.TryGetValue(head, out List<FileInfo>? list))
                {
                    list = new List<FileInfo>();
                    byHead[head] = list;
                }

                list.Add(file);
            }

            foreach (var sameHead in byHead.Values.Where(l => l.Count > 1))
            {
                if (_cancel) break;

                var byFull = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                foreach (FileInfo file in sameHead)
                {
                    string? full = FullHash(file.FullName);
                    if (full is null) continue;
                    if (!byFull.TryGetValue(full, out List<FileInfo>? list))
                    {
                        list = new List<FileInfo>();
                        byFull[full] = list;
                    }

                    list.Add(file);
                }

                foreach (var same in byFull.Values.Where(l => l.Count() > 1))
                {
                    // Первый файл оставляем, остальные — дубликаты на удаление.
                    foreach (FileInfo duplicate in same.OrderBy(f => f.FullName).Skip(1))
                        duplicates.Add((duplicate.FullName, duplicate.Length, duplicate.LastWriteTimeUtc));
                }
            }
        }

        ReplaceWithFiles(target, duplicates);
        target.Note = $"Проверено файлов: {candidates.Count:N0}, дубликатов: {duplicates.Count}";
    }

    private static string? HeadHash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            byte[] buffer = new byte[64 * 1024];
            int read = stream.Read(buffer, 0, buffer.Length);
            return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read)));
        }
        catch
        {
            return null;
        }
    }

    private static string? FullHash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Заменяет единственную цель набором отдельных файлов.</summary>
    private void ReplaceWithFiles(CleanupTarget target, List<(string Path, long Size, DateTime Modified)> files)
    {
        target.Exists = files.Count > 0;
        target.FileSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.OrderByDescending(f => f.Size))
            target.FileSizes.TryAdd(Paths.WithoutLongPrefix(file.Path), file.Size);
        target.FilePaths = target.FileSizes.Keys.ToList();
        target.Size = target.FileSizes.Values.Sum();
        target.ItemCount = target.FilePaths.Count;
    }

    private static IEnumerable<string> SafeFixedDrives()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { return Array.Empty<string>(); }

        var result = new List<string>();
        foreach (DriveInfo drive in drives)
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady) result.Add(drive.Name);
            }
            catch { }
        }

        return result;
    }

    /// <summary>
    /// Общие параметры обхода каталогов. Скрытые и системные записи не пропускаем (AttributesToSkip = 0) —
    /// ровно как при обычном Directory.EnumerateFiles, иначе размеры перестанут совпадать с картой диска.
    /// </summary>
    private static readonly EnumerationOptions Enumeration = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0
    };

    public static (long Size, long Count) MeasureDirectory(string path) => MeasureDirectory(path, CancellationToken.None);

    public static (long Size, long Count) MeasureDirectory(string path, CancellationToken token) =>
        MeasureDirectory(path, token, null);

    private static (long Size, long Count) MeasureDirectory(string path, CancellationToken token,
        Predicate<string>? skip)
    {
        long size = 0;
        long count = 0;

        try
        {
            // Обход по уровням: на каталогах вроде SoftwareDistribution\Download (713 файлов
            // в 11 417 подкаталогах) перечисление одного каталога упирается в задержку файловой
            // системы, поэтому каталоги одного уровня обходят несколько потоков.
            var level = new ConcurrentBag<string>();
            level.Add(path);

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2),
                CancellationToken = token
            };

            while (!level.IsEmpty && !token.IsCancellationRequested)
            {
                var next = new ConcurrentBag<string>();

                Parallel.ForEach(level, options, current =>
                {
                    FileSystemInfo[] entries;

                    try
                    {
                        // Размер берётся из записи каталога, которую уже вернула Windows.
                        // new FileInfo(путь) на каждый файл — это отдельный запрос метаданных:
                        // на каталогах вроде WinSxS\Manifests он дороже в десятки раз.
                        entries = new DirectoryInfo(Paths.ToLong(current)).GetFileSystemInfos("*", Enumeration);
                    }
                    catch { return; }

                    long localSize = 0;
                    long localCount = 0;

                    foreach (FileSystemInfo entry in entries)
                    {
                        if (token.IsCancellationRequested) break;
                        if (skip is not null && (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || skip(entry.FullName)))
                            continue;

                        if (entry is DirectoryInfo dir)
                        {
                            try
                            {
                                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                next.Add(dir.FullName);
                            }
                            catch { }
                        }
                        else if (entry is FileInfo file)
                        {
                            try
                            {
                                localSize += file.Length;
                                localCount++;
                            }
                            catch { }
                        }
                    }

                    if (localSize != 0) Interlocked.Add(ref size, localSize);
                    if (localCount != 0) Interlocked.Add(ref count, localCount);
                });

                level = next;
            }
        }
        catch { }

        return (size, count);
    }
}

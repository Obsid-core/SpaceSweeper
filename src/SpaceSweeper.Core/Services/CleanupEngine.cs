using System.Diagnostics;
using System.Runtime.InteropServices;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

public sealed class DeleteOptions
{
    /// <summary>Перемещать в корзину, а не удалять окончательно.</summary>
    public bool UseRecycleBin { get; init; } = true;

    /// <summary>Удалять только файлы, но не корневые папки категории.</summary>
    public bool KeepCategoryFolders { get; init; } = true;

    public IReadOnlyCollection<string> KeepFiles { get; init; } = Array.Empty<string>();

    public TimeSpan RecycleBinTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Безопасное удаление: корзина, проверка защиты, журнал и отчёт по каждому пути.</summary>
public sealed class CleanupEngine
{
    private static readonly string UserProfile = Paths.Normalize(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private static readonly string[] NeverTouch = CleanupRules.NeverTouch.Select(Paths.Normalize)
        .Where(path => path.Length > 0).ToArray();

    private readonly AppLog _log;
    private readonly AppSettings? _settings;

    public CleanupEngine(AppLog log, AppSettings? settings = null)
    {
        _log = log;
        _settings = settings;
    }

    public event Action<CleanupCategory, CleanupTarget>? TargetStarted;
    public event Action<CleanupCategory, CleanupTarget>? TargetFinished;

    public async Task<CleanupSession> ExecuteAsync(IEnumerable<CleanupCategory> categories,
        DeleteOptions options, CancellationToken token = default)
    {
        var session = new CleanupSession();
        var keptFiles = new KeptFiles(options.KeepFiles);

        // Опираемся на выбор пользователя, а не на ранее измеренные размеры:
        // иначе очистка молча ничего не делает, если измерение не запускали.
        var selected = categories.Where(c => c.IsSelected).ToList();

        foreach (CleanupCategory category in selected)
        {
            if (token.IsCancellationRequested) break;

            var report = new CleanupReport { CategoryId = category.Id, CategoryTitle = category.Title };
            session.Reports.Add(report);

            foreach (CleanupTarget target in category.Targets)
            {
                if (token.IsCancellationRequested) break;
                bool special = target.Path is "::recyclebin" or "::restorepoints" or "::winsxs" or "::hibernation";
                if (!special && !Paths.Exists(target.Path) && target.FilePaths.Count == 0)
                {
                    // Цель-маркер («Большие файлы», «Дубликаты», «Старые загрузки») получает путь
                    // вида «::largefiles», а чистить её можно только по списку из измерения.
                    // Раньше такая цель молча пропускалась — пользователь нажимал «Очистить»,
                    // а в отчёте не появлялось ничего (C-01).
                    if (target.Path.StartsWith("::", StringComparison.Ordinal))
                    {
                        var skipped = new CleanupResult
                        {
                            Path = string.IsNullOrWhiteSpace(target.DisplayName) ? target.Path : target.DisplayName,
                            Outcome = CleanupOutcome.Skipped,
                            Error = "Список файлов пуст: сначала выполните измерение"
                        };
                        report.Results.Add(skipped);
                        _log.Write("cleanup", $"{category.Title} | {target.Path} | {skipped.Outcome} | 0 | {skipped.Error}");
                    }

                    continue;
                }

                TargetStarted?.Invoke(category, target);
                CleanupResult result = special
                    ? await Task.Run(() => HandleSpecialAsync(target, token)).ConfigureAwait(false)
                    : await Task.Run(() => ProcessTarget(target, options, keptFiles, token)).ConfigureAwait(false);
                TargetFinished?.Invoke(category, target);
                report.Results.Add(result);
                _log.Write("cleanup", $"{category.Title} | {target.Path} | {result.Outcome} | {result.FreedBytes} | {result.Error}");
            }
        }

        session.FinishedUtc = DateTime.UtcNow;
        _log.Write("session", $"freed={session.FreedBytes};count={session.DeletedCount};failed={session.FailedCount}");
        return session;
    }

    private CleanupResult ProcessTarget(CleanupTarget target, DeleteOptions options, KeptFiles keptFiles, CancellationToken token)
    {
        string path = Paths.Expand(target.Path);

        if (!path.StartsWith("::", StringComparison.Ordinal))
        {
            string? protection = GetProtection(path, keptFiles);
            if (protection is not null)
                return new CleanupResult { Path = path, Outcome = CleanupOutcome.Protected, Error = protection };
        }

        if (target.FilePaths.Count > 0)
            return ProcessBatch(target.DisplayName, options, keptFiles, token, batch =>
            {
                foreach (string file in target.FilePaths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (token.IsCancellationRequested) break;
                    if (GetProtection(file, keptFiles) is not null)
                    {
                        batch.Protected++;
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(Paths.ToLong(file));
                        if (info.Exists) batch.Entries.Add(new DeletionEntry(file, info.Length, 1, false));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        batch.Failed++;
                    }
                }
            });

        if (token.IsCancellationRequested)
            return Interrupted(path, 0, 0, 0);
        if (Directory.Exists(path))
            return ProcessBatch(path, options, keptFiles, token, batch => PlanDirectory(path, batch, options, keptFiles, token));
        if (File.Exists(path))
            return ProcessFile(path, options);

        return new CleanupResult { Path = path, Outcome = CleanupOutcome.Skipped, Error = "Не найдено" };
    }

    private string? GetProtection(string path, KeptFiles keptFiles)
    {
        if (IsBlockedPath(path)) return "Защищённый системный путь";
        if (_settings?.IsExcluded(path) == true) return "Исключено пользователем в настройках";
        if (keptFiles.Contains(path)) return "Файл снят с выбора в предпросмотре";

        string? current = Path.GetFullPath(Paths.WithoutLongPrefix(path));
        while (current is not null)
        {
            if (IsReparsePoint(current)) return "Путь проходит через ссылку или junction либо недоступен";
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(Paths.ToLong(path)).HasFlag(FileAttributes.ReparsePoint); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private sealed class KeptFiles
    {
        private readonly HashSet<string> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

        public KeptFiles(IEnumerable<string> paths)
        {
            foreach (string path in paths)
            {
                string normalized = Paths.NormalizeForCleanup(path);
                if (normalized.Length == 0) continue;
                _files.Add(normalized);
                string parent = Paths.ParentOfNormalized(normalized);
                while (parent.Length > 0 && _directories.Add(parent))
                    parent = Paths.ParentOfNormalized(parent);
            }
        }

        public bool Contains(string path) => _files.Count > 0 && _files.Contains(Paths.NormalizeForCleanup(path));

        public bool IsInside(string directory) =>
            _directories.Count > 0 && _directories.Contains(Paths.NormalizeForCleanup(directory));
    }

    private sealed record DeletionEntry(string Path, long Size, long Count, bool IsDirectory);

    private sealed class DeletionBatch
    {
        public List<DeletionEntry> Entries { get; } = new();
        public int Protected { get; set; }
        public int Failed { get; set; }
    }

    // Папка может попасть в план только после проверки всех детей.
    private void PlanDirectory(string directory, DeletionBatch batch, DeleteOptions options,
        KeptFiles keptFiles, CancellationToken token, bool isRoot = true)
    {
        int start = batch.Entries.Count;
        int previousProtected = batch.Protected;
        int previousFailed = batch.Failed;
        try
        {
            foreach (FileSystemInfo entry in new DirectoryInfo(Paths.ToLong(directory)).EnumerateFileSystemInfos())
            {
                if (token.IsCancellationRequested) return;
                string path = Paths.WithoutLongPrefix(entry.FullName);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || IsBlockedPath(path) ||
                    _settings?.IsExcluded(path) == true || keptFiles.Contains(path))
                {
                    batch.Protected++;
                    continue;
                }

                if (entry is DirectoryInfo)
                    PlanDirectory(path, batch, options, keptFiles, token, isRoot: false);
                else if (entry is FileInfo file)
                    batch.Entries.Add(new DeletionEntry(path, file.Length, 1, false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            batch.Failed++;
        }

        if (isRoot || token.IsCancellationRequested || batch.Protected != previousProtected ||
            batch.Failed != previousFailed || _settings?.ContainsExclusion(directory) == true || keptFiles.IsInside(directory))
            return;

        if (options.UseRecycleBin)
        {
            long size = 0;
            long count = 0;
            for (int i = start; i < batch.Entries.Count; i++)
            {
                size += batch.Entries[i].Size;
                count += batch.Entries[i].Count;
            }
            batch.Entries.RemoveRange(start, batch.Entries.Count - start);
            batch.Entries.Add(new DeletionEntry(directory, size, count, true));
        }
        else
        {
            batch.Entries.Add(new DeletionEntry(directory, 0, 0, true));
        }
    }

    private CleanupResult ProcessBatch(string path, DeleteOptions options, KeptFiles keptFiles, CancellationToken token,
        Action<DeletionBatch> prepare)
    {
        var batch = new DeletionBatch();
        prepare(batch);

        long freed = 0;
        long moved = 0;
        long count = 0;
        var recycle = new List<DeletionEntry>();
        foreach (DeletionEntry entry in batch.Entries)
        {
            if (token.IsCancellationRequested) break;
            if (GetProtection(entry.Path, keptFiles) is not null ||
                (entry.IsDirectory && _settings?.ContainsExclusion(entry.Path) == true))
            {
                batch.Protected++;
                continue;
            }

            try
            {
                string longPath = Paths.ToLong(entry.Path);
                if (!entry.IsDirectory)
                {
                    var info = new FileInfo(longPath);
                    if (!info.Exists) continue;
                    if (info.IsReadOnly) info.IsReadOnly = false;
                }

                if (options.UseRecycleBin)
                {
                    recycle.Add(entry);
                }
                else
                {
                    if (entry.IsDirectory) Directory.Delete(longPath, recursive: false);
                    else File.Delete(longPath);
                    freed += entry.Size;
                    count += entry.Count;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                batch.Failed++;
            }
        }

        if (recycle.Count > 0 && !token.IsCancellationRequested)
        {
            var movedPaths = SendManyToRecycleBin(recycle.Select(entry => entry.Path).ToList())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (DeletionEntry entry in recycle)
            {
                if (movedPaths.Contains(entry.Path))
                {
                    moved += entry.Size;
                    count += entry.Count;
                }
                else if (File.Exists(entry.Path) || Directory.Exists(entry.Path))
                {
                    batch.Failed++;
                }
            }
        }

        if (token.IsCancellationRequested) return Interrupted(path, freed, moved, count);

        return new CleanupResult
        {
            Path = path,
            Outcome = batch.Failed > 0 || (batch.Protected > 0 && count == 0) ? CleanupOutcome.Failed
                : options.UseRecycleBin ? CleanupOutcome.MovedToRecycleBin : CleanupOutcome.Deleted,
            FreedBytes = freed,
            MovedBytes = moved,
            DeletedCount = count,
            ProtectedItems = batch.Protected,
            Error = batch.Failed > 0 || batch.Protected > 0
                ? $"Не обработано объектов: {batch.Failed + batch.Protected} (защищено: {batch.Protected})"
                : null
        };
    }

    private static CleanupResult Interrupted(string path, long freed, long moved, long count) => new()
    {
        Path = path,
        Outcome = CleanupOutcome.Failed,
        FreedBytes = freed,
        MovedBytes = moved,
        DeletedCount = count,
        Error = $"Очистка прервана пользователем: обработано объектов {count}"
    };

    private CleanupResult ProcessFile(string file, DeleteOptions options)
    {
        try
        {
            var info = new FileInfo(Paths.ToLong(file));
            if (!info.Exists)
                return new CleanupResult { Path = file, Outcome = CleanupOutcome.Skipped, Error = "Не найдено" };

            long size = info.Length;
            if (info.IsReadOnly) info.IsReadOnly = false;

            if (options.UseRecycleBin)
            {
                if (SendToRecycleBin(file))
                {
                    return new CleanupResult
                    {
                        Path = file,
                        Outcome = CleanupOutcome.MovedToRecycleBin,
                        MovedBytes = size,
                        DeletedCount = 1
                    };
                }

                // Пользователь выбрал корзину: если оболочка отказала, файл остаётся на диске,
                // безвозвратного File.Delete здесь быть не должно (C-02).
                return new CleanupResult
                {
                    Path = file,
                    Outcome = CleanupOutcome.Failed,
                    Error = "Не удалось переместить в корзину: файл оставлен на месте"
                };
            }

            File.Delete(Paths.ToLong(file));
            return new CleanupResult
            {
                Path = file,
                Outcome = CleanupOutcome.Deleted,
                FreedBytes = size,
                DeletedCount = 1
            };
        }
        catch (Exception ex)
        {
            return new CleanupResult
            {
                Path = file,
                Outcome = CleanupOutcome.Failed,
                Error = ex.Message
            };
        }
    }

    private static async Task<CleanupResult> HandleSpecialAsync(CleanupTarget target, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Interrupted(target.DisplayName, 0, 0, 0);

        if (target.Path == "::recyclebin")
        {
            (long size, long count) = RecycleBinInfo.GetSize();
            bool ok = RecycleBinInfo.Empty();
            return new CleanupResult
            {
                Path = "Корзина",
                Outcome = ok ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
                FreedBytes = ok ? size : 0,
                DeletedCount = ok ? count : 0,
                Error = ok ? null : "Не удалось очистить корзину"
            };
        }

        (string title, string file, string arguments) = target.Path switch
        {
            "::restorepoints" => ("Точки восстановления", "vssadmin.exe", "delete shadows /all /quiet"),
            "::winsxs" => ("Компоненты Windows (WinSxS)", "Dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /Quiet"),
            _ => ("Гибернация", "powercfg.exe", "/hibernate off")
        };
        try
        {
            string? error = await RunSystemToolAsync(file, arguments, token).ConfigureAwait(false);
            return new CleanupResult
            {
                Path = title,
                Outcome = error is null ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
                Error = error
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Interrupted(title, 0, 0, 0);
        }
    }

    internal static async Task<string?> RunSystemToolAsync(string file, string arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            string executable = Path.Combine(Environment.SystemDirectory, file);
            using var process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });

            if (process is null) return "Не удалось запустить системную команду";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                return "Системная команда не завершилась за 2 минуты";
            }

            return process.ExitCode == 0 ? null
                : $"Системная команда завершилась с кодом {process.ExitCode}. Проверьте права администратора";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"Ошибка системной команды ({file}): {ex.Message}";
        }
    }

    /// <summary>Проверяет, что путь нельзя удалять даже если он попал в правило.</summary>
    public static bool IsBlockedPath(string path)
    {
        string normalized = Paths.NormalizeForCleanup(Paths.Expand(path));
        if (normalized.Length == 0) return true;
        string name = normalized[(normalized.LastIndexOf('\\') + 1)..].TrimEnd('.', ' ');
        if (SystemPaths.IsPagingOrHibernationFile(name)) return true;

        if (SystemPaths.IsProtected(normalized) && !SystemPaths.IsCleanableCache(normalized))
            return true;

        // Не трогаем корень профиля и системные корни дисков.
        if (normalized.Equals(UserProfile, StringComparison.Ordinal)) return true;
        if (Paths.TrimTrailingSlash(normalized).Length <= 3) return true;

        foreach (string forbidden in NeverTouch)
        {
            if (normalized.Contains(forbidden, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    #region Корзина через IFileOperation

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IntPtr pfops, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(IntPtr popd);
        void SetProperties(IntPtr pproparray);
        void SetOwnerWindow(uint hwndOwner);
        void ApplyPropertiesToItem(IShellItem psiItem);
        void ApplyPropertiesToItems(IntPtr punkItems);
        void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName);
        void CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void DeleteItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszDeleteName);
        void DeleteItems(IntPtr punkItems);
        void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes,
            [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName);
        void PerformOperations();
        void GetAnyOperationsAborted(out bool pfAnyOperationsAborted);
    }

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), ClassInterface(ClassInterfaceType.None)]
    private class FileOperationClass { }

    private static readonly Guid ShellItemGuid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>CLSID_FileOperation (не путать с IID интерфейса IFileOperation).</summary>
    private static readonly Guid FileOperationClassId = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOF_ALLOWUNDO = 0x0040;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    /// <summary>
    /// Перемещает набор объектов в корзину одним пакетом.
    /// Пофайловый вызов создавал бы отдельный STA-поток на каждый файл — на тысячах файлов
    /// это занимает минуты и выглядит как зависание.
    /// </summary>
    public static IReadOnlyCollection<string> SendManyToRecycleBin(IReadOnlyList<string> paths)
    {
        var moved = new List<string>();
        if (paths.Count == 0) return moved;

        var thread = new Thread(() => moved = SendManyToRecycleBinSta(paths))
        {
            IsBackground = true,
            Name = "SpaceSweeper-RecycleBin"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromMinutes(10));
        return moved;
    }

    private static List<string> SendManyToRecycleBinSta(IReadOnlyList<string> paths)
    {
        var moved = new List<string>();
        try
        {
            var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClassId)!)!;
            operation.SetOperationFlags(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI);

            int queued = 0;
            foreach (string path in paths)
            {
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                try
                {
                    Guid riid = ShellItemGuid;
                    if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref riid, out IShellItem item) != 0 || item is null)
                        continue;

                    operation.DeleteItem(item, null);
                    Marshal.ReleaseComObject(item);
                    queued++;
                }
                catch { }
            }

            if (queued > 0)
            {
                operation.PerformOperations();
                operation.GetAnyOperationsAborted(out bool aborted);
                if (!aborted)
                {
                    foreach (string path in paths)
                        if (!File.Exists(path) && !Directory.Exists(path)) moved.Add(path);
                }
            }

            Marshal.ReleaseComObject(operation);
        }
        catch
        {
            // Ничего не подтверждаем: вызывающий код разберётся по фактическому состоянию файлов.
        }

        return moved;
    }

    /// <summary>
    /// Перемещает один файл или папку в корзину. Оболочка Windows требует однопоточный
    /// апартамент (STA), поэтому операция выполняется на отдельном потоке.
    /// </summary>
    public static bool SendToRecycleBin(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;

        bool result = false;
        var thread = new Thread(() => result = SendToRecycleBinSta(path))
        {
            IsBackground = true,
            Name = "SpaceSweeper-RecycleBin"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(60))) return false;
        return result;
    }

    private static bool SendToRecycleBinSta(string path)
    {
        try
        {
            Guid riid = ShellItemGuid;
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref riid, out IShellItem item);
            if (hr != 0 || item is null) return false;

            var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClassId)!)!;
            operation.SetOperationFlags(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI);
            operation.DeleteItem(item, null);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);

            Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);

            // Успех подтверждаем результатом: объект должен исчезнуть с исходного места.
            return !aborted && !File.Exists(path) && !Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    #endregion
}

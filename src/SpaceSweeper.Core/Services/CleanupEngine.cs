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

    public TimeSpan RecycleBinTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Безопасное удаление: корзина, проверка защиты, журнал и отчёт по каждому пути.</summary>
public sealed class CleanupEngine
{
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
                if (target.Path is "::recyclebin" or "::restorepoints" or "::winsxs" or "::hibernation")
                {
                    report.Results.Add(HandleSpecial(target, options));
                    continue;
                }

                if (!Paths.Exists(target.Path) && target.FilePaths.Count == 0)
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
                CleanupResult result = await Task.Run(() => ProcessTarget(target, options, token), token)
                    .ConfigureAwait(false);
                TargetFinished?.Invoke(category, target);
                report.Results.Add(result);
                _log.Write("cleanup", $"{category.Title} | {target.Path} | {result.Outcome} | {result.FreedBytes} | {result.Error}");
            }
        }

        session.FinishedUtc = DateTime.UtcNow;
        _log.Write("session", $"freed={session.FreedBytes};count={session.DeletedCount};failed={session.FailedCount}");
        return session;
    }

    private CleanupResult ProcessTarget(CleanupTarget target, DeleteOptions options, CancellationToken token)
    {
        string path = Paths.Expand(target.Path);

        if (_settings?.IsExcluded(path) == true)
        {
            return new CleanupResult
            {
                Path = path,
                Outcome = CleanupOutcome.Protected,
                Error = "Исключено пользователем в настройках"
            };
        }

        if (IsBlockedPath(path))
        {
            return new CleanupResult
            {
                Path = path,
                Outcome = CleanupOutcome.Protected,
                Error = "Защищённый системный путь"
            };
        }

        if (IsReparsePoint(path))
        {
            // Цель — junction или символьная ссылка: удаление ушло бы в реальную папку
            // за ссылкой, поэтому отказываемся (C-05).
            return new CleanupResult
            {
                Path = path,
                Outcome = CleanupOutcome.Protected,
                Error = "Цель является точкой повторной обработки (ссылка или junction): удаление не выполняется"
            };
        }

        // Для найденных измерением наборов (старые загрузки, большие файлы, дубликаты)
        // удаляем ровно эти файлы: сам путь-маркер на диске не существует (C-01).
        if (target.FilePaths.Count > 0)
            return ProcessExplicitFiles(target.FilePaths, options, token);

        if (Directory.Exists(path) || File.Exists(path))
        {
            return Directory.Exists(path)
                ? ProcessDirectory(path, target, options, token)
                : ProcessFile(path, options);
        }

        return new CleanupResult { Path = path, Outcome = CleanupOutcome.Skipped, Error = "Не найдено" };
    }

    /// <summary>Точка повторной обработки: junction, символическая ссылка, mount point.</summary>
    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(Paths.ToLong(path)).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            // Прочитать атрибуты не удалось (маркер, недоступный путь) — считаем обычным путём:
            // остальные проверки защиты продолжают действовать.
            return false;
        }
    }

    /// <summary>Удаляет перечисленные файлы (с пакетной отправкой в корзину при необходимости).</summary>
    private CleanupResult ProcessExplicitFiles(IReadOnlyList<string> files, DeleteOptions options, CancellationToken token)
    {
        long freed = 0;
        long moved = 0;
        long count = 0;
        int failed = 0;

        var existing = new List<(string Path, long Size)>();
        foreach (string file in files)
        {
            if (token.IsCancellationRequested) break;

            // Измеренный список не может обойти защиту системных путей (C-01).
            if (IsBlockedPath(file))
            {
                failed++;
                continue;
            }

            try
            {
                var info = new FileInfo(Paths.ToLong(file));
                if (!info.Exists) continue;
                if (info.IsReadOnly) info.IsReadOnly = false;
                existing.Add((file, info.Length));
            }
            catch
            {
                failed++;
            }
        }

        if (options.UseRecycleBin)
        {
            IReadOnlyCollection<string> movedPaths = SendManyToRecycleBin(existing.Select(e => e.Path).ToList());
            var movedSet = new HashSet<string>(movedPaths, StringComparer.OrdinalIgnoreCase);

            foreach ((string path, long size) in existing)
            {
                if (movedSet.Contains(path))
                {
                    moved += size;
                    count++;
                }
                else if (File.Exists(path))
                {
                    failed++;
                }
            }
        }
        else
        {
            foreach ((string path, long size) in existing)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    File.Delete(Paths.ToLong(path));
                    freed += size;
                    count++;
                }
                catch
                {
                    failed++;
                }
            }
        }

        string label = existing.Count > 0 ? Paths.LeafName(existing[0].Path) : "файлы";

        if (token.IsCancellationRequested)
        {
            // Отмена — это не успех: отчёт не должен говорить «удалено», если работу прервали (C-04).
            return new CleanupResult
            {
                Path = label,
                Outcome = CleanupOutcome.Failed,
                FreedBytes = freed,
                MovedBytes = moved,
                DeletedCount = count,
                Error = $"Очистка прервана пользователем: обработано файлов {count}"
            };
        }

        return new CleanupResult
        {
            Path = label,
            Outcome = failed == 0 ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
            FreedBytes = freed,
            MovedBytes = moved,
            DeletedCount = count,
            Error = failed > 0 ? $"Не удалось обработать файлов: {failed}" : null
        };
    }

    private CleanupResult ProcessDirectory(string dir, CleanupTarget target, DeleteOptions options, CancellationToken token)
    {
        long freed = 0;
        long moved = 0;
        long count = 0;
        int failed = 0;

        // Внутри категории чистим содержимое, саму папку оставляем, чтобы приложения не ломались.
        List<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(Paths.ToLong(dir)).ToList();
        }
        catch (Exception ex)
        {
            return new CleanupResult
            {
                Path = dir,
                Outcome = CleanupOutcome.Failed,
                Error = ex.Message
            };
        }

        // Сначала считаем размеры и отбрасываем символьные ссылки: они не наши.
        var candidates = new List<string>(entries.Count);
        long[] sizes = new long[entries.Count];
        long[] counts = new long[entries.Count];

        for (int i = 0; i < entries.Count; i++)
        {
            if (token.IsCancellationRequested) break;

            string entry = entries[i];
            try
            {
                if (Directory.Exists(entry))
                {
                    if (new DirectoryInfo(Paths.ToLong(entry)).Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    (long size, long items) = CleanupMeasurer.MeasureDirectory(entry);
                    candidates.Add(entry);
                    sizes[i] = size;
                    counts[i] = items;
                }
                else
                {
                    var fi = new FileInfo(Paths.ToLong(entry));
                    if (!fi.Exists) continue;
                    if (fi.IsReadOnly) fi.IsReadOnly = false;
                    candidates.Add(entry);
                    sizes[i] = fi.Length;
                    counts[i] = 1;
                }
            }
            catch
            {
                failed++;
            }
        }

        if (options.UseRecycleBin)
        {
            if (token.IsCancellationRequested)
            {
                return new CleanupResult
                {
                    Path = dir,
                    Outcome = CleanupOutcome.Failed,
                    Error = "Очистка прервана пользователем: удаление не выполнялось"
                };
            }

            // Один пакетный вызов вместо отдельного STA-потока на каждый файл.
            IReadOnlyCollection<string> movedPaths = SendManyToRecycleBin(candidates);
            var movedSet = new HashSet<string>(movedPaths, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < entries.Count; i++)
            {
                string entry = entries[i];
                if (!movedSet.Contains(entry)) continue;
                moved += sizes[i];
                count += counts[i];
            }

            foreach (string entry in candidates)
            {
                if (movedSet.Contains(entry)) continue;

                // Файл мог исчезнуть сам — это не ошибка.
                if (!File.Exists(entry) && !Directory.Exists(entry)) continue;

                // Пользователь просил корзину: молча удалять безвозвратно нельзя.
                failed++;
            }
        }
        else
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                if (!candidates.Contains(entries[i])) continue;

                try
                {
                    if (Directory.Exists(entries[i]))
                        Directory.Delete(Paths.ToLong(entries[i]), true);
                    else
                        File.Delete(Paths.ToLong(entries[i]));

                    freed += sizes[i];
                    count += counts[i];
                }
                catch
                {
                    failed++;
                }
            }
        }

        if (token.IsCancellationRequested)
        {
            // Отмена во время удаления: отчитываемся как о неудаче и показываем,
            // сколько объектов реально успели обработать (C-04).
            return new CleanupResult
            {
                Path = dir,
                Outcome = CleanupOutcome.Failed,
                FreedBytes = freed,
                MovedBytes = moved,
                DeletedCount = count,
                Error = $"Очистка прервана пользователем: обработано объектов {count}"
            };
        }

        return new CleanupResult
        {
            Path = dir,
            Outcome = failed == 0 ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
            FreedBytes = freed,
            MovedBytes = moved,
            DeletedCount = count,
            Error = failed > 0 ? $"Не удалось обработать объектов: {failed}" : null
        };
    }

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

    private CleanupResult HandleSpecial(CleanupTarget target, DeleteOptions options)
    {
        switch (target.Path)
        {
            case "::recyclebin":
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
            case "::restorepoints":
            {
                bool ok = RunProcess("vssadmin.exe", "delete shadows /all /quiet");
                return new CleanupResult
                {
                    Path = "Точки восстановления",
                    Outcome = ok ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
                    Error = ok ? null : "Требуются права администратора"
                };
            }
            case "::winsxs":
            {
                bool ok = RunProcess("Dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /Quiet");
                return new CleanupResult
                {
                    Path = "Компоненты Windows (WinSxS)",
                    Outcome = ok ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
                    Error = ok ? null : "Требуются права администратора"
                };
            }
            case "::hibernation":
            {
                bool ok = RunProcess("powercfg.exe", "/hibernate off");
                return new CleanupResult
                {
                    Path = "Гибернация",
                    Outcome = ok ? CleanupOutcome.Deleted : CleanupOutcome.Failed,
                    Error = ok ? null : "Требуются права администратора"
                };
            }
            default:
                return new CleanupResult
                {
                    Path = target.Path,
                    Outcome = CleanupOutcome.Skipped,
                    Error = "Не поддерживается"
                };
        }
    }

    private static bool RunProcess(string file, string arguments)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return false;
            process.WaitForExit(120_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Проверяет, что путь нельзя удалять даже если он попал в правило.</summary>
    public static bool IsBlockedPath(string path)
    {
        string normalized = Paths.Normalize(path);
        if (normalized.Length == 0) return true;

        if (SystemPaths.IsProtected(normalized) && !SystemPaths.IsCleanableCache(normalized))
            return true;

        string userProfile = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        // Не трогаем корень профиля и системные корни дисков.
        if (normalized.Equals(userProfile, StringComparison.Ordinal)) return true;
        if (Paths.TrimTrailingSlash(normalized).Length <= 3) return true;

        foreach (string never in CleanupRules.NeverTouch)
        {
            string forbidden = Paths.Normalize(never);
            if (forbidden.Length > 0 && normalized.Contains(forbidden, StringComparison.Ordinal)) return true;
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

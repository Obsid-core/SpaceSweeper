using System.Diagnostics;
using System.Reflection;
using System.Text;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.AuditProbe;

/// <summary>
/// Аудит ядра SpaceSweeper: каждый пункт — воспроизведение конкретного дефекта.
/// Печатает НАБЛЮДАЮ/ОЖИДАЮ и итоговый счётчик дефектов (exit code = 1 при наличии дефектов).
/// </summary>
internal static class Program
{
    private static string _root = string.Empty;
    private static string _cwd = string.Empty;
    private static string _filter = string.Empty;
    private static readonly AppLog Log = new();
    private static readonly List<string> Findings = new();

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        _filter = args.Length > 0 ? args[0] : string.Empty;
        _cwd = Environment.CurrentDirectory;
        _root = Path.Combine(Path.GetTempPath(), "SpaceSweeperAudit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Console.WriteLine($"== SpaceSweeper.Core audit probe ==");
        Console.WriteLine($"sandbox      : {_root}");
        Console.WriteLine($"user profile : {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}");
        Console.WriteLine($"LongPathsEnabled(registry) : {LongPathsEnabled()}");
        Console.WriteLine();

        Safe("C01 маркерные категории с FilePaths", C01_MarkerWithFilePaths);
        Safe("C02 сбой корзины -> безвозвратное удаление", C02_RecycleBinFallback);
        Safe("C03 ::olddownloads не измеряется", C03_OldDownloads);
        Safe("C04 потерянные байты в карте (BlockedNames)", C04_BlockedNamesBytes);
        Safe("C05 классификация", C05_Classification);
        Safe("C06 IsBlockedPath ложное срабатывание", C06_BlockedPathFalsePositive);
        Safe("C07 суммы по категориям", C07_CategorySums);
        Safe("C08 длинные пути (>260)", C08_LongPaths);
        Safe("C09 отмена сканирования", C09_Cancel);
        Safe("C10 ресурсы при повторных сканированиях", C10_Resources);
        Safe("C11 парная/квадратичная стоимость удаления", C11_DeleteCost);
        Safe("C12 отмена во время очистки", C12_CleanupCancel);
        Safe("C13 точка повторной обработки (junction)", C13_Junction);
        Safe("C14 неготовый диск", C14_NotReadyDrive);
        Safe("C15 доступ запрещён", C15_AccessDenied);
        Safe("C16 предел глубины", C16_DepthLimit);
        Safe("C17 достижимость ProcessFile из правил", C17_ProcessFileReachable);
        // C19-C23 — диагностическая обвязка, которой была доказана причина ложных сбоев корзины
        // (смешанные разделители '/' в путях ⇒ E_INVALIDARG в SHCreateItemFromParsingName, мой артефакт стенда).
        // Вопрос закрыт, повторные прогоны только зря засыпают корзину пользователя — оставлены незарегистрированными.
        Safe("C18 учёт перемещённого в корзину (изолированно)", C18_RecycleAccounting);
        Safe("C24 недоступный сетевой путь", C24_UnreachableNetworkPath);
        Safe("C25 дубликаты (реальный профиль)", C25_DuplicatesRealProfile);

        Console.WriteLine();
        Console.WriteLine("===== ИТОГ =====");
        Console.WriteLine($"Воспроизведённых дефектов: {Findings.Count}");
        foreach (string f in Findings)
            Console.WriteLine("  • " + f);

        CleanupSandbox();
        return Findings.Count == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- helpers

    private static void Safe(string title, Action check)
    {
        if (_filter.Length > 0 && !title.Contains(_filter, StringComparison.OrdinalIgnoreCase)) return;
        Console.WriteLine("----------------------------------------------------------------");
        Console.WriteLine(">>> " + title);
        try
        {
            check();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    !! проверка прервана исключением: {ex.GetType().Name}: {ex.Message}");
        }
        Console.WriteLine();
    }

    private static void Defect(string id, string summary, string severity)
    {
        Findings.Add($"[{severity}] {id}: {summary}");
        Console.WriteLine($"    ДЕФЕКТ [{severity}] {id}: {summary}");
    }

    private static void Ok(string note) => Console.WriteLine("    OK: " + note);

    private static string MakeDir(string relative)
    {
        // Разделители только '\\': оболочка (SHCreateItemFromParsingName) отвергает смешанные пути
        // с E_INVALIDARG — иначе проверки корзины дают ложные срабатывания.
        string p = Path.Combine(_root, relative).Replace('/', '\\');
        Directory.CreateDirectory(p);
        return p;
    }

    private static string MakeFile(string path, int bytes)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        if (bytes > 0) fs.SetLength(bytes);
        return path;
    }

    private static int CountEntries(string path, bool longPrefix)
    {
        try
        {
            string p = longPrefix ? @"\\?\" + path : path;
            return new DirectoryInfo(p).EnumerateFileSystemInfos().Count();
        }
        catch
        {
            return -1;
        }
    }

    private static bool RunIcacls(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("icacls.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process? p = Process.Start(psi);
            if (p is null) return false;
            string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(20000);
            if (p.ExitCode != 0) Console.WriteLine($"    icacls {args} -> exit {p.ExitCode}: {outp.Trim()}");
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    icacls недоступен: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static CleanupTarget T(string path, string? display = null, params string[] filePaths)
    {
        var t = new CleanupTarget
        {
            Path = path,
            DisplayName = display ?? Path.GetFileName(path),
            Kind = CleanupKind.Files,
        };
        t.FilePaths.AddRange(filePaths);
        return t;
    }

    private static CleanupCategory Cat(string id, string title, params CleanupTarget[] targets)
    {
        var c = new CleanupCategory
        {
            Id = id,
            Title = title,
            Description = title,
            Recommended = true,
            IsSelected = true,
        };
        c.Targets.AddRange(targets);
        return c;
    }

    private static CleanupSession Exec(CleanupCategory cat, bool recycle, CancellationToken token = default)
        => new CleanupEngine(Log).ExecuteAsync(new[] { cat }, new DeleteOptions { UseRecycleBin = recycle }, token)
            .GetAwaiter().GetResult();

    private static string Describe(CleanupSession s)
    {
        var r = s.Reports.SelectMany(x => x.Results).ToList();
        string outcomes = r.Count == 0
            ? "<результатов нет>"
            : string.Join(", ", r.Select(x => $"{x.Outcome}(freed={x.FreedBytes},moved={x.MovedBytes},count={x.DeletedCount})"));
        return $"reports={s.Reports.Count} results={r.Count} freed={s.FreedBytes} moved={s.MovedBytes} " +
               $"count={s.DeletedCount} failed={s.FailedCount} protected={s.ProtectedCount} [{outcomes}]";
    }

    private static SpaceNode DirNode(string path, string name) =>
        new() { Path = path, Name = name, IsDirectory = true };

    private static SpaceNode FileNode(string path, string name, long size) =>
        new() { Path = path, Name = name, IsDirectory = false, Size = size, FileCount = 1 };

    private static long LongPathsEnabled()
    {
        try
        {
            object? v = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", null);
            return v is int i ? i : -1;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------ C25

    private static void C25_DuplicatesRealProfile()
    {
        // MeasureDuplicates сканирует реальный профиль (Downloads/Documents/Pictures/Videos/Music/Desktop),
        // перенаправить корни нельзя, поэтому кладём в Downloads пару одинаковых файлов, проверяем и убираем их.
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads))
        {
            Console.WriteLine("    папка Downloads отсутствует — проверка пропущена");
            return;
        }

        string a = Path.Combine(downloads, "auditsweeper_dup_a.bin");
        string b = Path.Combine(downloads, "auditsweeper_dup_b.bin");
        var payload = new byte[5 * 1024 * 1024];
        new Random(1234).NextBytes(payload);
        try
        {
            File.WriteAllBytes(a, payload);
            File.WriteAllBytes(b, payload);
            List<CleanupCategory> cats = CleanupRules.BuildAdvanced().Where(c => c.Id == "duplicates").ToList();
            CleanupTarget target = cats[0].Targets[0];
            Console.WriteLine($"    цель: Id={cats[0].Id}, Path={target.Path}, в Downloads положена пара одинаковых файлов по 5 МиБ");
            long t0 = Environment.TickCount64;
            new CleanupMeasurer().MeasureAllAsync(cats).GetAwaiter().GetResult();
            long ms = Environment.TickCount64 - t0;
            bool hasA = target.FilePaths.Any(p => p.EndsWith("auditsweeper_dup_a.bin", StringComparison.OrdinalIgnoreCase));
            bool hasB = target.FilePaths.Any(p => p.EndsWith("auditsweeper_dup_b.bin", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"    НАБЛЮДАЮ: замер занял {ms} мс; Size={target.Size}, ItemCount={target.ItemCount}, " +
                              $"FilePaths={target.FilePaths.Count}, наша пара: a={hasA}, b={hasB}, Note=\"{target.Note}\"");
            Console.WriteLine("    ОЖИДАЮ  : ровно один файл из пары попадает в список дубликатов (второй остаётся оригиналом)");
            if (hasA == hasB)
            {
                Defect("D25", "CleanupMeasurer.MeasureDuplicates (CleanupMeasurer.cs:215-324) не различает копию и оригинал " +
                              $"для пары идентичных файлов в Downloads: оба найдены = {hasA && hasB}, ни один не найден = {!hasA && !hasB}",
                    "средняя");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    MeasureAllAsync(duplicates) выбросил {ex.GetType().Name}: {ex.Message}");
            Defect("D25", $"CleanupMeasurer.MeasureDuplicates выбрасывает {ex.GetType().Name} на реальном профиле", "средняя");
        }
        finally
        {
            foreach (string p in new[] { a, b })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }

    // ------------------------------------------------------------------ C24

    private static void C24_UnreachableNetworkPath()
    {
        // Сетевого тома в стенде нет, но недостижимый UNC-путь воспроизводит «сетевой диск без доступа».
        const string unc = @"\\127.0.0.1\spacesweeper_audit_no_such_share";
        Console.WriteLine($"    Directory.Exists({unc}) = {Directory.Exists(unc)}");

        long t0 = Environment.TickCount64;
        try
        {
            SpaceNode node = new DiskScanner().ScanAsync(unc, new ScanOptions { ExcludeSystem = false }).GetAwaiter().GetResult();
            long ms = Environment.TickCount64 - t0;
            Console.WriteLine($"    ScanAsync(недоступный сетевой путь) -> Size={node.Size}, файлов={node.FileCount}, папок={node.FolderCount}, " +
                              $"{ms} мс, исключения нет");
            if (ms > 15_000)
            {
                Defect("D24", $"обход недоступного сетевого пути не ограничен по времени ({ms} мс): карта диска будет «висеть», " +
                              "пока Windows не отвалится по таймауту SMB", "низкая");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    ScanAsync(недоступный сетевой путь) выбросил {ex.GetType().Name} через {Environment.TickCount64 - t0} мс: {ex.Message}");
            Defect("D24", $"DiskScanner.ScanAsync выбрасывает {ex.GetType().Name} на недоступном сетевом пути вместо пустого узла", "низкая");
        }

        t0 = Environment.TickCount64;
        try
        {
            (long size, long count) = CleanupMeasurer.MeasureDirectory(unc);
            Console.WriteLine($"    MeasureDirectory(недоступный сетевой путь) -> {size}:{count} за {Environment.TickCount64 - t0} мс");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    MeasureDirectory(недоступный сетевой путь) выбросил {ex.GetType().Name}");
            Defect("D24", $"CleanupMeasurer.MeasureDirectory выбрасывает {ex.GetType().Name} на недоступном сетевом пути", "низкая");
        }

        t0 = Environment.TickCount64;
        (long bsize, long bcount) = RecycleBinInfo.GetSize();
        Console.WriteLine($"    RecycleBinInfo.GetSize() -> {bsize}:{bcount} за {Environment.TickCount64 - t0} мс (сетевые диски пропускаются)");
    }

    // ------------------------------------------------------------------ C01

    private static void RecycleVariantLongPath()
    {
        // C: реалистичный триггер — путь длиннее 240 символов (LongPathsEnabled=0; ровно для этого есть Paths.ToLong).
        string deep = MakeDir("c02-deep");
        var sb = new StringBuilder(deep);
        while (sb.Length < 250)
        {
            sb.Append("\\d");
            Directory.CreateDirectory(sb.ToString());
        }
        string longDir = sb.ToString();
        string victim = MakeFile(Path.Combine(longDir, "victim.bin"), 8192);
        string directVictim = MakeFile(Path.Combine(longDir, "direct.bin"), 8192);
        Console.WriteLine($"    [C: длинный путь] длина пути к файлу = {victim.Length}; Paths.ToLong добавляет префикс = " +
                          $"{Paths.ToLong(victim).StartsWith(@"\\?\", StringComparison.Ordinal)}");

        // Пробуем на ОТДЕЛЬНОМ файле: иначе прямой вызов унесёт в корзину сам объект теста.
        bool direct = CleanupEngine.SendToRecycleBin(directVictim);
        Console.WriteLine($"    [C: длинный путь] прямой CleanupEngine.SendToRecycleBin(путь {directVictim.Length} симв.) = {direct}; " +
                          $"файл исчез = {!File.Exists(directVictim)}");
        if (direct || !File.Exists(directVictim))
        {
            Console.WriteLine("    [C: длинный путь] оболочка принимает и такой путь — вариант C триггером не является");
        }

        long binBefore = RecycleBinInfo.GetSize().Count;
        CleanupSession s = Exec(Cat("c02-c", "c02-c", T(victim)), recycle: true);
        long binAfter = RecycleBinInfo.GetSize().Count;
        bool gone = !File.Exists(victim) && !File.Exists(Paths.ToLong(victim));
        Console.WriteLine($"    [C: длинный путь] ExecuteAsync(UseRecycleBin=true): {Describe(s)}");
        Console.WriteLine($"    [C: длинный путь] файл исчез = {gone}; элементов в корзине {binBefore} -> {binAfter}");
        if (gone && binAfter <= binBefore)
        {
            Console.WriteLine("    [C: длинный путь] НАБЛЮДАЮ: файл уничтожен безвозвратно (в корзине не появился)");
            Console.WriteLine("    [C: длинный путь] ОЖИДАЮ  : Outcome=Failed, файл на диске остаётся");
            Defect("D2", "CleanupEngine.ProcessFile (CleanupEngine.cs:314-325) при сбое перемещения в корзину безвозвратно " +
                         "удаляет файл, хотя пользователь выбрал корзину (воспроизведено вариантом C: путь длиннее 240 " +
                         "символов — оболочка такие пути не принимает, а Paths.ToLong к ним не применяется)",
                "высокая");
        }

        // Зеркальная проверка: цель-ПАПКА с длинным путём — пакетный вызов получает пути вида \\?\... от оболочки-неприемлемого вида.
        string deep2 = MakeDir("c02-deep2");
        var sb2 = new StringBuilder(deep2);
        while (sb2.Length < 250)
        {
            sb2.Append("\\e");
            Directory.CreateDirectory(sb2.ToString());
        }
        string longDir2 = sb2.ToString();
        MakeFile(Path.Combine(longDir2, "one.bin"), 4096);
        MakeFile(Path.Combine(longDir2, "two.bin"), 2048);
        long binBefore2 = RecycleBinInfo.GetSize().Count;
        CleanupSession s2 = Exec(Cat("c02-d", "c02-d", T(longDir2)), recycle: true);
        long binAfter2 = RecycleBinInfo.GetSize().Count;
        int left = Directory.GetFiles(longDir2).Length;
        Console.WriteLine($"    [D: длинная папка] ExecuteAsync(UseRecycleBin=true): {Describe(s2)}; осталось файлов {left} из 2; " +
                          $"корзина {binBefore2} -> {binAfter2}");
        if (left == 2 && binAfter2 == binBefore2)
        {
            Defect("D23", "CleanupEngine.ProcessDirectory не может очистить папку с длинным путём в корзину: пути, полученные " +
                          "от Directory.EnumerateFileSystemEntries(Paths.ToLong(dir)), оболочка отвергает (E_INVALIDARG), поэтому " +
                          "все объекты получают Outcome=Failed — «Удалить в корзину» для таких папок не работает (безвозвратная " +
                          "очистка той же папки работает)",
                "низкая");
        }
    }

    private static void C01_MarkerWithFilePaths()
    {
        // CleanupRules отдаёт «::largefiles»/«::duplicates»/«::olddownloads» как Path,
        // а найденные файлы — в FilePaths.
        string dir = MakeDir("c01");
        string victim = MakeFile(Path.Combine(dir, "victim.bin"), 4096);

        var marker = Cat("large-files", "Большие файлы", T("::largefiles", "Большие файлы", victim));
        CleanupSession s = Exec(marker, recycle: false);
        bool gone = !File.Exists(victim);
        Console.WriteLine($"    НАБЛЮДАЮ: ExecuteAsync(target.Path=\"::largefiles\", FilePaths=[victim]), UseRecycleBin=false -> " +
                          $"{Describe(s)}; файл существует после очистки: {!gone}");
        Console.WriteLine("    ОЖИДАЮ  : удаление файла (как в категории «Большие файлы» из UI), freed=4096, results>=1");
        if (!gone)
            Defect("D1", "категории «Большие файлы»/«Дубликаты»/«Старые загрузки» не удаляют ничего: CleanupEngine.ExecuteAsync " +
                         "отбрасывает маркерный Path на строке 58 (Paths.Exists) до проверки target.FilePaths на строке 102",
                "высокая");

        // контроль: тот же файл, но Path = реальный путь
        string dir2 = MakeDir("c01-control");
        string control = MakeFile(Path.Combine(dir2, "control.bin"), 4096);
        CleanupSession s2 = Exec(Cat("control", "control", T(control)), recycle: false);
        bool controlGone = !File.Exists(control);
        Console.WriteLine($"    КОНТРОЛЬ: target.Path = реальный путь -> {Describe(s2)}; файл удалён: {controlGone}");
        if (controlGone && !gone)
            Console.WriteLine("    => причина именно в маркерном Path, а не в движке удаления");
    }

    // ------------------------------------------------------------------ C02

    private static void C02_RecycleBinFallback()
    {
        Console.WriteLine("    ProcessFile(): если UseRecycleBin=true и SendToRecycleBin() вернул false,");
        Console.WriteLine("    управление всё равно уходит на безусловный File.Delete (CleanupEngine.cs:314-325).");
        RecycleVariant("A: путь с префиксом \\\\?\\", "c02-a", p => @"\\?\" + p, setCwd: false);
        RecycleVariant("B: относительный путь", "c02-b", p => Path.GetFileName(p), setCwd: true);
        RecycleVariantLongPath();

        // положительный контроль: оболочка справляется — учёт перемещённого/освобождённого верен?
        string dir = MakeDir("c02-ok/cache");
        MakeFile(Path.Combine(dir, "one.bin"), 4096);
        MakeFile(Path.Combine(dir, "two.bin"), 2048);
        long binBefore = RecycleBinInfo.GetSize().Count;
        CleanupSession s = Exec(Cat("c02-ok", "c02-ok", T(dir)), recycle: true);
        long binAfter = RecycleBinInfo.GetSize().Count;
        bool empty = Directory.GetFiles(dir).Length == 0;
        Console.WriteLine($"    КОНТРОЛЬ (рабочая корзина): {Describe(s)}; папка пуста: {empty}; элементов в корзине {binBefore} -> {binAfter}");
        if (s.MovedBytes == 6144 && s.FreedBytes == 0 && s.DeletedCount == 2 && empty)
            Ok("при успешном перемещении в корзину учёт moved/freed/count корректен");
        else
            Console.WriteLine("    !! контроль учёта перемещённого не сошёлся — требует отдельного разбора");
    }

    private static void RecycleVariant(string label, string sub, Func<string, string> argFor, bool setCwd)
    {
        string dir = MakeDir(sub);
        string probe = MakeFile(Path.Combine(dir, "probe.bin"), 4096);
        string probeArg = argFor(probe);
        if (setCwd) Directory.SetCurrentDirectory(dir);
        bool direct = CleanupEngine.SendToRecycleBin(probeArg);
        bool probeGone = !File.Exists(probe);
        if (setCwd) Directory.SetCurrentDirectory(_cwd);
        Console.WriteLine($"    [{label}] прямой вызов CleanupEngine.SendToRecycleBin({probeArg}) = {direct}; файл исчез = {probeGone}");
        if (direct || probeGone)
        {
            Console.WriteLine($"    [{label}] оболочка принимает такой путь — для демонстрации вариант непригоден");
            return;
        }

        string victim = MakeFile(Path.Combine(dir, "victim.bin"), 8192);
        string victimArg = argFor(victim);
        long binBefore = RecycleBinInfo.GetSize().Count;
        CleanupSession s;
        if (setCwd) Directory.SetCurrentDirectory(dir);
        try
        {
            s = Exec(Cat(sub, sub, T(victimArg)), recycle: true);
        }
        finally
        {
            if (setCwd) Directory.SetCurrentDirectory(_cwd);
        }
        bool victimGone = !File.Exists(victim);
        long binAfter = RecycleBinInfo.GetSize().Count;
        Console.WriteLine($"    [{label}] ExecuteAsync(UseRecycleBin=true): {Describe(s)}");
        Console.WriteLine($"    [{label}] файл исчез = {victimGone}; элементов в корзине {binBefore} -> {binAfter}");
        if (victimGone && binAfter <= binBefore)
        {
            Console.WriteLine($"    [{label}] НАБЛЮДАЮ: файл уничтожен безвозвратно (в корзине не появился)");
            Console.WriteLine($"    [{label}] ОЖИДАЮ  : Outcome=Failed, файл на диске остаётся");
            Defect("D2", "CleanupEngine.ProcessFile (CleanupEngine.cs:314-325) при сбое перемещения в корзину безвозвратно " +
                         $"удаляет файл, хотя пользователь выбрал корзину (воспроизведено вариантом {label})",
                "высокая");
        }
        else if (victimGone)
        {
            Ok($"[{label}] файл ушёл в корзину (в корзине +{binAfter - binBefore} элементов) — поведение корректное");
        }
        else
        {
            Console.WriteLine($"    [{label}] файл остался на диске");
        }
    }

    // ------------------------------------------------------------------ C03

    private static void C03_OldDownloads()
    {
        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads))
        {
            Console.WriteLine("    Downloads отсутствует — проверка пропущена");
            return;
        }

        string oldFile = MakeFile(Path.Combine(downloads, $"spacesweeper-audit-old-{Guid.NewGuid():N}.dat"), 4096);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-60));
        try
        {
            var measurer = new CleanupMeasurer();
            // t24: у MeasureOldDownloads теперь две перегрузки — (target) и (target, folder).
            // GetMethod("MeasureOldDownloads", ...) на них бросал AmbiguousMatchException и ронял весь
            // пробник; берём однопараметрическую перегрузку явно.
            MethodInfo? mi = typeof(CleanupMeasurer)
                .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "MeasureOldDownloads" && m.GetParameters().Length == 1);
            if (mi is null)
            {
                Console.WriteLine("    MeasureOldDownloads не найден — проверка пропущена");
                return;
            }

            var markerTarget = T("::olddownloads", "Старые загрузки");
            mi.Invoke(measurer, new object[] { markerTarget });
            Console.WriteLine($"    НАБЛЮДАЮ: MeasureOldDownloads(target.Path=\"::olddownloads\") -> Size={markerTarget.Size}, " +
                              $"ItemCount={markerTarget.ItemCount}, FilePaths={markerTarget.FilePaths.Count}, Exists={markerTarget.Exists}");

            var realTarget = T(downloads, "Downloads");
            mi.Invoke(measurer, new object[] { realTarget });
            bool found = realTarget.FilePaths.Any(p => string.Equals(p, oldFile, StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"    КОНТРОЛЬ: тот же метод с target.Path = реальная папка Downloads -> Size={realTarget.Size}, " +
                              $"ItemCount={realTarget.ItemCount}, наш файл найден: {found}");

            Console.WriteLine("    ОЖИДАЮ  : категория «Старые загрузки» находит файлы старше 30 дней (Size>=4096)");
            if (markerTarget.Size == 0 && found)
                Defect("D4", "CleanupMeasurer.MeasureOldDownloads (CleanupMeasurer.cs:131-154) перечисляет файлы по " +
                             "target.Path, где лежит литеральный маркер «::olddownloads» — исключение DirectoryNotFoundException " +
                             "проглатывается, категория всегда показывает 0 байт и не удаляет ничего",
                    "высокая");

            // публичный путь: то, что видит пользователь
            var advanced = CleanupRules.BuildAdvanced().FirstOrDefault(c => c.Id == "old-downloads");
            if (advanced is not null)
            {
                new CleanupMeasurer().MeasureAllAsync(new[] { advanced }).GetAwaiter().GetResult();
                Console.WriteLine($"    Публичный MeasureAllAsync(BuildAdvanced→old-downloads): TotalSize={advanced.TotalSize}, " +
                                  $"TotalItems={advanced.TotalItems}, HasContent={advanced.HasContent}, " +
                                  $"FilePaths={advanced.Targets.Sum(t => t.FilePaths.Count)}, Note={advanced.Targets.FirstOrDefault()?.Note}");
            }
        }
        finally
        {
            try { File.Delete(oldFile); } catch { }
        }
    }

    // ------------------------------------------------------------------ C04

    private static void C04_BlockedNamesBytes()
    {
        string tree = MakeDir("c04/tree");
        MakeFile(Path.Combine(tree, "normal.txt"), 400);
        MakeFile(Path.Combine(tree, "desktop.ini"), 100);
        MakeFile(Path.Combine(tree, "pagefile.sys"), 200);
        string sub = MakeDir("c04/tree/sub");
        MakeFile(Path.Combine(sub, "data.bin"), 300);
        long realBytes = 400 + 100 + 200 + 300;

        (long Size, long Count) measured = CleanupMeasurer.MeasureDirectory(tree);
        var scanner = new DiskScanner();
        var options = new ScanOptions { ExcludeSystem = false, MaxDepth = 32 };
        SpaceNode node = scanner.ScanAsync(tree, options).GetAwaiter().GetResult();
        Console.WriteLine($"    Дерево: normal.txt=400, desktop.ini=100, pagefile.sys=200, sub/data.bin=300 (итого {realBytes})");
        Console.WriteLine($"    НАБЛЮДАЮ: DiskScanner(ExcludeSystem=false).Size={node.Size}, FileCount={node.FileCount}, FolderCount={node.FolderCount}");
        Console.WriteLine($"    КОНТРОЛЬ: CleanupMeasurer.MeasureDirectory того же дерева -> Size={measured.Size}, Count={measured.Count}");
        Console.WriteLine("    ОЖИДАЮ  : Size == 1000 (как считает сам же Core при измерении очистки)");
        if (node.Size != realBytes)
            Defect("D8", "DiskScanner (DiskScanner.cs:151) безусловно пропускает имена из SystemPaths.BlockedNames " +
                         $"(desktop.ini, pagefile.sys, hiberfil.sys, swapfile.sys, $Recycle.Bin, System Volume Information …): " +
                         $"карта показывает {node.Size} из {realBytes} байт даже при включённой настройке IncludeSystemInMap, " +
                         "а MeasureDirectory те же байты считает — суммы карты и размеров очистки расходятся",
                "средняя");

        // усечение по глубине считается по другому правилу
        MakeFile(Path.Combine(sub, "desktop.ini"), 700);
        long full = scanner.ScanAsync(tree, new ScanOptions { ExcludeSystem = false, MaxDepth = 32 })
            .GetAwaiter().GetResult().Children.First(c => c.Name == "sub").Size;
        long truncated = scanner.ScanAsync(tree, new ScanOptions { ExcludeSystem = false, MaxDepth = 0 })
            .GetAwaiter().GetResult().Children.First(c => c.Name == "sub").Size;
        Console.WriteLine($"    Узлы: sub при полном обходе = {full}, sub при MaxDepth=0 (deepNode через MeasureDirectory) = {truncated}");
        if (truncated != full)
            Defect("D9", "DiskScanner (DiskScanner.cs:158-173) при достижении MaxDepth считает размер поддерева через " +
                         "CleanupMeasurer.MeasureDirectory, которая не применяет ни BlockedNames, ни защиту, ни пропуск " +
                         $"reparse-точек: размер папки меняется ({full} -> {truncated}) в зависимости от глубины обхода",
                "низкая");
    }

    // ------------------------------------------------------------------ C05

    private static void C05_Classification()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var analyzer = new SpaceAnalyzer(new AppCatalog());
        var root = DirNode(@"C:\", "C:");

        var cases = new (string Path, SpaceCategory Expected, string Comment)[]
        {
            (Path.Combine(profile, "AppData", "Local", "Google", "Chrome", "User Data"), SpaceCategory.Caches, "кэш Chrome лежит в AppData\\Local"),
            (Path.Combine(profile, "AppData", "Local", "Microsoft", "Edge", "User Data"), SpaceCategory.Caches, "кэш Edge"),
            (Path.Combine(profile, "AppData", "Local", "Temp"), SpaceCategory.Caches, "временная папка"),
            (Path.Combine(profile, "AppData", "Roaming"), SpaceCategory.Caches, "roaming"),
            (Path.Combine(profile, "AppData", "Local"), SpaceCategory.Caches, "сама папка AppData\\Local"),
            (Path.Combine(profile, "Documents", "My Games"), SpaceCategory.Documents, "папка с сейвами игр, а не игра"),
            (@"C:\Backup\game archives", SpaceCategory.Other, "бэкап, не игра"),
            (@"C:\Program Files\SomeApp", SpaceCategory.Applications, "обычная программа"),
            (@"C:\Windows", SpaceCategory.System, "система"),
            (Path.Combine(profile, "Downloads"), SpaceCategory.Downloads, "загрузки"),
        };

        foreach (var c in cases)
        {
            var child = DirNode(c.Path, Path.GetFileName(c.Path.TrimEnd('\\')));
            root.Children.Add(child);
        }

        analyzer.Classify(root);
        Console.WriteLine($"    user profile: {profile}");
        foreach (var c in cases)
        {
            var child = root.Children.First(n => n.Path == c.Path);
            string mark = child.Category == c.Expected ? "ok " : "МИМО";
            Console.WriteLine($"    {mark} {child.Category,-12} (ожидалось {c.Expected,-12}) {c.Path}   // {c.Comment}");
        }

        var appDataLocal = root.Children.First(n => n.Path == Path.Combine(profile, "AppData", "Local", "Google", "Chrome", "User Data"));
        if (appDataLocal.Category != SpaceCategory.Caches)
            Defect("D6", "SpaceAnalyzer.GuessCategory (SpaceAnalyzer.cs:91-121) относит к кэшам только " +
                         "…\\AppData\\Local\\Temp, …\\LocalLow, …\\Local\\Packages, сам узел …\\AppData\\Local и …\\Roaming; " +
                         "любая папка вида …\\AppData\\Local\\<Приложение> (Chrome/Edge/Discord и т.п. — основной объём кэшей) " +
                         "попадает в «Прочее». Доля категории «Кэши» на карте оказывается заниженной",
                "средняя");

        var saves = root.Children.First(n => n.Path == Path.Combine(profile, "Documents", "My Games"));
        var backup = root.Children.First(n => n.Path == @"C:\Backup\game archives");
        if (saves.Category == SpaceCategory.Games || backup.Category == SpaceCategory.Games)
            Defect("D5", "SpaceAnalyzer.GuessCategory сопоставляет AppCatalog.LauncherFolderMarkers подстрокой " +
                         "(«\\games\\», «\\game\\», «\\steamapps\\» …), поэтому папки с сейвами (Documents\\My Games) и " +
                         "бэкапы («game archives») помечаются как «Игры»; проверка идёт раньше Applications/Downloads",
                "низкая");
    }

    // ------------------------------------------------------------------ C06

    private static void C06_BlockedPathFalsePositive()
    {
        var cases = new (string Path, bool Expected, string Comment)[]
        {
            (@"D:\Backup\Windows\System32", false, "обычная папка бэкапа"),
            (@"D:\Archive\Program Files\WindowsApps", false, "архив"),
            (@"C:\Users\Public\Documents\Windows Defender", false, "документы пользователя"),
            (@"C:\Windows\System32", true, "реальная защита"),
            (@"C:\Windows\Temp", false, "разрешённая системная очистка"),
            (@"C:\Temp\myfolder", false, "обычная папка"),
        };
        foreach (var c in cases)
        {
            bool actual = CleanupEngine.IsBlockedPath(c.Path);
            string mark = actual == c.Expected ? "ok " : "МИМО";
            Console.WriteLine($"    {mark} IsBlockedPath({c.Path}) = {actual} (ожидалось {c.Expected})   // {c.Comment}");
        }
        if (CleanupEngine.IsBlockedPath(@"D:\Backup\Windows\System32"))
            Defect("D3", "CleanupEngine.IsBlockedPath (CleanupEngine.cs:426-447) ищет строки из CleanupRules.NeverTouch " +
                         "как подстроку в любом месте пути, поэтому не относящиеся к системе папки " +
                         "(D:\\Backup\\Windows\\System32, …\\Program Files\\WindowsApps) навсегда попадают в «Защищённые» " +
                         "и их нельзя очистить даже как обычный пользовательский мусор",
                "низкая");
    }

    // ------------------------------------------------------------------ C07

    private static void C07_CategorySums()
    {
        // дерево: корень 1000 (файл 400 в корне + папка 600 с файлом 600)
        var root = DirNode(@"D:\", "D:");
        root.Size = 1000;
        var looseFile = FileNode(@"D:\image.iso", "image.iso", 400);
        var dir = DirNode(@"D:\Projects", "Projects");
        dir.Size = 600;
        dir.Category = SpaceCategory.Documents;
        dir.Children.Add(FileNode(@"D:\Projects\video.mkv", "video.mkv", 600));
        root.Children.Add(looseFile);
        root.Children.Add(dir);

        var sums = SpaceAnalyzer.SumByCategory(root);
        long total = sums.Values.Sum();
        Console.WriteLine($"    Дерево: корень=1000, файл в корне=400, папка Projects=600");
        Console.WriteLine($"    НАБЛЮДАЮ: SumByCategory = {{{string.Join(", ", sums.Select(kv => kv.Key + "=" + kv.Value))}}} -> сумма {total} " +
                          $"({(root.Size == 0 ? 0 : total * 100.0 / root.Size):0.#}% от размера корня)");
        Console.WriteLine("    ОЖИДАЮ  : сумма категорий = 1000 (100%)");
        if (total != root.Size)
            Defect("D7", "SpaceAnalyzer.SumByCategory (SpaceAnalyzer.cs:179-207) обходит только узлы-папки и пропускает сам корень, " +
                         "поэтому файлы, лежащие прямо в корне диска (образы ISO, архивы, фильмы в D:\\), не попадают ни в одну " +
                         $"категорию: сумма долей даёт {total * 100.0 / root.Size:0.#}% вместо 100%",
                "низкая");

        // контроль: без файлов в корне двойного счёта нет
        var root2 = DirNode(@"E:\", "E:");
        root2.Size = 1000;
        var dir2 = DirNode(@"E:\Projects", "Projects");
        dir2.Size = 1000;
        dir2.Category = SpaceCategory.Documents;
        dir2.Children.Add(FileNode(@"E:\Projects\a.bin", "a.bin", 400));
        dir2.Children.Add(FileNode(@"E:\Projects\b.bin", "b.bin", 600));
        root2.Children.Add(dir2);
        var sums2 = SpaceAnalyzer.SumByCategory(root2);
        Console.WriteLine($"    КОНТРОЛЬ (файлы только внутри папки): {{{string.Join(", ", sums2.Select(kv => kv.Key + "=" + kv.Value))}}} " +
                          $"(ожидалось Documents=1000)");
        if (sums2.Values.Sum() != 1000)
            Console.WriteLine("    !! контроль не сходится — возможен двойной счёт");
        else
            Ok("двойного отнесения байтов между категориями не обнаружено");
    }

    // ------------------------------------------------------------------ C08

    private static void C08_LongPaths()
    {
        var sb = new StringBuilder(Path.Combine(_root, "c08"));
        while (sb.Length < 320) sb.Append("\\" + new string('d', 40));
        string deep = sb.ToString();
        try
        {
            Directory.CreateDirectory(@"\\?\" + deep);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    не удалось создать глубокий путь: {ex.GetType().Name}: {ex.Message} — проверка пропущена");
            return;
        }

        string raw = Path.Combine(deep, "victim.bin");
        using (var fs = new FileStream(@"\\?\" + raw, FileMode.Create, FileAccess.Write)) fs.SetLength(4096);
        Console.WriteLine($"    Длина пути: {raw.Length} символов");
        Console.WriteLine($"    File.Exists(raw)={File.Exists(raw)}, Directory.Exists(raw)={Directory.Exists(raw)}, " +
                          $"File.Exists(\\\\?\\raw)={File.Exists(@"\\?\" + raw)}");
        Console.WriteLine($"    Paths.Exists(raw)={Paths.Exists(raw)}, Paths.ToLong(raw) начинается с \\\\?\\ : " +
                          $"{(Paths.ToLong(raw).StartsWith(@"\\?\") ? "да" : "нет")}");
        (long Size, long Count) m = CleanupMeasurer.MeasureDirectory(deep);
        Console.WriteLine($"    CleanupMeasurer.MeasureDirectory(deep) = {m.Size}:{m.Count} байт/файлов");

        Console.WriteLine($"    Directory.Exists(deep)={Directory.Exists(deep)}, EnumerateFileSystemInfos(deep)={CountEntries(deep, false)}, " +
                          $"EnumerateFileSystemInfos(\\\\?\\deep)={CountEntries(deep, true)}");

        // СНАЧАЛА скан: файл ещё на месте, поэтому потери байтов видно достоверно
        var node = new DiskScanner().ScanAsync(deep, new ScanOptions { ExcludeSystem = false })
            .GetAwaiter().GetResult();
        Console.WriteLine($"    СКАНЕР(deep) при живом файле: Size={node.Size}, FileCount={node.FileCount} (ожидалось 4096/1)");
        if (node.Size == 4096 && node.FileCount == 1)
            Ok("сканер обходит папку с путём длиннее 260 символов без потери байтов");
        else
            Defect("D10", $"DiskScanner теряет содержимое папки с длинным путём (>260): при фактических 4096 байтах " +
                          $"в дереве {node.Size} байт и {node.FileCount} файлов (DiskScanner.cs:120 Paths.ToLong, " +
                          "перечисление DirectoryInfo)",
                "средняя");

        var target = T(raw, "victim.bin");
        var cat = Cat("long", "long", target);
        CleanupSession s = Exec(cat, recycle: false);
        bool gone = !File.Exists(@"\\?\" + raw);
        Console.WriteLine($"    ОЧИСТКА: ExecuteAsync(target.Path = длинный путь без префикса) -> {Describe(s)}; файл удалён: {gone}");
        Console.WriteLine("    ОЖИДАЮ  : длинные пути обрабатываются так же, как короткие (Paths.ToLong применяется и к оболочке)");
        if (gone && s.FreedBytes == 4096)
            Ok("безвозвратное удаление по длинному пути работает и учитывается верно");
        else
            Defect("D10b", $"ExecuteAsync по длинному пути не удалил файл: {Describe(s)}, файл на месте: {!gone}", "средняя");
    }

    // ------------------------------------------------------------------ C09

    private static void C09_Cancel()
    {
        string tree = MakeDir("c09/tree");
        for (int i = 0; i < 300; i++)
        {
            string d = Path.Combine(tree, "d" + i);
            Directory.CreateDirectory(d);
            for (int j = 0; j < 20; j++) MakeFile(Path.Combine(d, "f" + j + ".bin"), 64);
        }

        long expectedBytes = 300L * 20 * 64;
        var s0 = new DiskScanner();
        SpaceNode full = s0.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
        Console.WriteLine($"    Полный скан: {full.Size} байт, файлов {full.FileCount}, папок {full.FolderCount} " +
                          $"(ожидалось {expectedBytes} байт, 6000 файлов)");

        var s1 = new DiskScanner();
        s1.Cancel();                                     // отмена ДО старта
        SpaceNode n1 = s1.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
        Console.WriteLine($"    НАБЛЮДАЮ: Cancel() до ScanAsync -> Size={n1.Size}, файлов {n1.FileCount}, папок {n1.FolderCount}");
        Console.WriteLine("    ОЖИДАЮ  : отменённый скан завершается немедленно (0 файлов)");
        if (n1.FileCount > 0)
            Defect("D11", "DiskScanner.ScanAsync (DiskScanner.cs:46) сбрасывает _cancelRequested в false в начале работы, " +
                          "поэтому вызов Cancel() перед стартом (или гонка «Стоп»→«Старт» из UI) молча игнорируется — " +
                          $"скан продолжается и обходит все {n1.FileCount} файлов",
                "низкая");

        var s2 = new DiskScanner();
        ScanProgress? last = null;
        s2.ProgressChanged += p => last = p;
        var task = s2.ScanAsync(tree, new ScanOptions { ProgressIntervalMs = 1 });
        Thread.Sleep(20);
        s2.Cancel();
        SpaceNode n2 = task.GetAwaiter().GetResult();
        Console.WriteLine($"    Cancel() во время скана -> Size={n2.Size}, файлов {n2.FileCount}, папок {n2.FolderCount}, " +
                          $"последний прогресс: папок {(last?.FoldersScanned ?? -1)}");
        if (n2.FileCount < full.FileCount)
            Ok($"отмена во время скана работает: обход прерван на {n2.FileCount} из {full.FileCount} файлов, без исключений");
        else
            Console.WriteLine("    отмена во время скана не подтверждена (скан успел завершиться) — не считается дефектом");

        // повторное использование того же сканера после отменённого прохода
        var s3 = new DiskScanner();
        s3.Cancel();
        s3.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
        SpaceNode n3 = s3.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
        Console.WriteLine($"    ПОВТОРНОЕ ИСПОЛЬЗОВАНИЕ после отмены: Size={n3.Size}, файлов {n3.FileCount} " +
                          $"(ожидалось {expectedBytes}/{full.FileCount})");
        if (n3.FileCount != full.FileCount || n3.Size != expectedBytes)
            Defect("D11b", $"Повторный ScanAsync тем же экземпляром DiskScanner после отмены даёт неполный результат: " +
                           $"{n3.Size} байт / {n3.FileCount} файлов вместо {expectedBytes} / {full.FileCount}", "средняя");
        else
            Ok("тот же экземпляр DiskScanner после отмены сканирует корректно");

        // CleanupMeasurer: та же схема сброса флага отмены на входе (CleanupMeasurer.cs:20-22)
        var measurer = new CleanupMeasurer();
        var mc = new CleanupCategory { Id = "m", Title = "m", Description = "m", Recommended = true, IsSelected = true };
        mc.Targets.Add(T(tree));
        measurer.Cancel();
        measurer.MeasureAllAsync(new[] { mc }).GetAwaiter().GetResult();
        Console.WriteLine($"    CleanupMeasurer.Cancel() до MeasureAllAsync -> Size={mc.TotalSize}, Items={mc.TotalItems}, " +
                          $"HasContent={mc.HasContent}");
        if (mc.TotalSize == expectedBytes)
            Defect("D12", "CleanupMeasurer.MeasureAllAsync (CleanupMeasurer.cs:22) сбрасывает _cancel в false в начале работы, " +
                          $"поэтому Cancel() перед стартом (или гонка «Стоп»→«Измерить») игнорируется и замер выполняется полностью: " +
                          $"{mc.TotalSize} байт вместо пропуска",
                "низкая");
        else
            Ok("CleanupMeasurer после предварительной отмены замер не выполнил (ожидаемое поведение)");
    }

    // ------------------------------------------------------------------ C10

    private static void C10_Resources()
    {
        string tree = MakeDir("c10/tree");
        for (int i = 0; i < 25; i++)
        {
            string d = Path.Combine(tree, "d" + i);
            Directory.CreateDirectory(d);
            for (int j = 0; j < 8; j++) MakeFile(Path.Combine(d, "f" + j + ".bin"), 128);
        }

        var reused = new DiskScanner();
        for (int i = 0; i < 3; i++) reused.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
        CleanupMeasurer.MeasureDirectory(tree);

        Process p = Process.GetCurrentProcess();
        p.Refresh();
        long h0 = p.HandleCount;
        long m0 = GC.GetTotalMemory(true);

        for (int i = 0; i < 25; i++)
        {
            var scanner = new DiskScanner();
            scanner.ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
            CleanupMeasurer.MeasureDirectory(tree);
        }

        p.Refresh();
        long h1 = p.HandleCount;
        long m1 = GC.GetTotalMemory(true);
        Console.WriteLine($"    25 повторных сканирований (каждый раз новый DiskScanner + MeasureDirectory):");
        Console.WriteLine($"    дескрипторы {h0} -> {h1} (Δ{h1 - h0}), managed heap {m0 / 1024} КБ -> {m1 / 1024} КБ (Δ{(m1 - m0) / 1024} КБ)");
        if (h1 - h0 > 40 || m1 - m0 > 10 * 1024 * 1024)
            Defect("D12", $"утечка ресурсов при повторных сканированиях: дескрипторы +{h1 - h0}, heap +{(m1 - m0) / 1024} КБ " +
                          "за 25 проходов", "средняя");
        else
            Ok("утечек дескрипторов и памяти на 25 повторных сканированиях не обнаружено");
    }

    // ------------------------------------------------------------------ C11

    private static void C11_DeleteCost()
    {
        Console.WriteLine("    ProcessDirectory, ветка без корзины: CleanupEngine.cs:276 делает candidates.Contains(entries[i]) " +
                          "для каждой записи (List<string>, линейный поиск).");
        double t1 = TimeDelete("c11/small", 2000);
        double t2 = TimeDelete("c11/big", 8000);
        Console.WriteLine($"    НАБЛЮДАЮ: 2000 файлов {t1:0} мс, 8000 файлов {t2:0} мс (рост в {t2 / Math.Max(t1, 1):0.0}x при 4x файлов)");
        Console.WriteLine("    ОЖИДАЮ  : линейный рост ~4x");
        if (t2 / Math.Max(t1, 1) > 8 && t2 > 400)
            Defect("D13", $"удаление без корзины масштабируется хуже линейного из-за O(n²) поиска в List (2000 файлов {t1:0} мс, " +
                          $"8000 файлов {t2:0} мс)", "низкая");
        else
            Ok($"квадратичный эффект на достижимых размерах не подтверждён (2000={t1:0} мс, 8000={t2:0} мс)");
    }

    private static double TimeDelete(string sub, int files)
    {
        string dir = MakeDir(sub);
        for (int i = 0; i < files; i++) MakeFile(Path.Combine(dir, "f" + i + ".bin"), 1);
        var sw = Stopwatch.StartNew();
        Exec(Cat(sub, sub, T(dir)), recycle: false);
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    // ------------------------------------------------------------------ C12

    private static void C12_CleanupCancel()
    {
        bool falseSuccess = false;

        // A: корзина + отмена в самом начале (файлов мало, чтобы не засорять корзину, если отмена опоздает)
        string dirA = MakeDir("c12/a");
        for (int i = 0; i < 5; i++) MakeFile(Path.Combine(dirA, "f" + i + ".bin"), 100);
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            CleanupSession sa = Exec(Cat("c12a", "c12a", T(dirA)), recycle: true, cts.Token);
            int leftA = Directory.GetFiles(dirA).Length;
            Console.WriteLine($"    A (корзина, токен уже отменён): осталось файлов {leftA} из 5 -> {Describe(sa)}");
            if (leftA > 0 && sa.Reports.SelectMany(r => r.Results).Any(r => r.Outcome == CleanupOutcome.Deleted))
            {
                falseSuccess = true;
                Console.WriteLine("    !! отчёт сообщает Deleted, хотя ни один файл не тронут");
            }
        }

        // B: безвозвратно + токен отменён до старта (детерминированно)
        string dirB = MakeDir("c12/b");
        for (int i = 0; i < 300; i++) MakeFile(Path.Combine(dirB, "f" + i + ".bin"), 10);
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            CleanupSession sb = Exec(Cat("c12b", "c12b", T(dirB)), recycle: false, cts.Token);
            int leftB = Directory.GetFiles(dirB).Length;
            Console.WriteLine($"    B (безвозвратно, токен отменён до старта): осталось файлов {leftB} из 300 -> {Describe(sb)}");
            if (leftB > 0 && sb.Reports.SelectMany(r => r.Results).Any(r => r.Outcome == CleanupOutcome.Deleted))
                falseSuccess = true;
        }

        // C: отмена в середине удаления — часть файлов уже удалена
        string dirC = MakeDir("c12/c");
        int filesC = 6000;
        for (int i = 0; i < filesC; i++) MakeFile(Path.Combine(dirC, "f" + i + ".bin"), 1);
        using (var cts = new CancellationTokenSource())
        {
            cts.CancelAfter(200);
            CleanupSession sc = Exec(Cat("c12c", "c12c", T(dirC)), recycle: false, cts.Token);
            int leftC = Directory.GetFiles(dirC).Length;
            Console.WriteLine($"    C (безвозвратно, отмена через 200 мс): удалено {filesC - leftC} из {filesC} -> {Describe(sc)}");
            if (leftC > 0 && sc.Reports.SelectMany(r => r.Results).Any(r => r.Outcome == CleanupOutcome.Deleted))
            {
                falseSuccess = true;
                Console.WriteLine($"    !! частичное удаление ({filesC - leftC}/{filesC}) отчиталось как полный успех Deleted");
            }
        }

        // D: отмена ровно в момент, когда удаление уже началось (детерминированно, без опоры на задержку)
        string dirD = MakeDir("c12/d");
        int filesD = 4000;
        for (int i = 0; i < filesD; i++) MakeFile(Path.Combine(dirD, "f" + i + ".bin"), 1);
        using (var cts = new CancellationTokenSource())
        {
            var catD = Cat("c12d", "c12d", T(dirD));
            Task<CleanupSession> running = Task.Run(() => Exec(catD, recycle: false, cts.Token));
            var sw = Stopwatch.StartNew();
            int leftD = filesD;
            while (sw.ElapsedMilliseconds < 15000 && leftD >= filesD && !running.IsCompleted)
            {
                Thread.Sleep(3);
                leftD = Directory.GetFiles(dirD).Length;
            }

            cts.Cancel();
            CleanupSession sd = running.GetAwaiter().GetResult();
            leftD = Directory.GetFiles(dirD).Length;
            Console.WriteLine($"    D (отмена после начала удаления, через {sw.ElapsedMilliseconds} мс): удалено {filesD - leftD} " +
                              $"из {filesD} -> {Describe(sd)}");
            if (leftD > 0 && sd.Reports.SelectMany(r => r.Results).Any(r => r.Outcome == CleanupOutcome.Deleted))
            {
                falseSuccess = true;
                Console.WriteLine($"    !! частичное удаление ({filesD - leftD}/{filesD}) отчиталось как полный успех Deleted");
            }
            else if (leftD == 0)
            {
                Console.WriteLine("    (скан успел удалить всё до отмены — случай не показателен)");
            }
        }

        Console.WriteLine("    ОЖИДАЮ  : отмена даёт отдельный исход (прервано) либо Failed, а не Deleted");
        if (falseSuccess)
            Defect("D14", "CleanupEngine.ProcessDirectory (CleanupEngine.cs:213-215 обрыв замера, :275 обрыв удаления, :295-303) " +
                          "при отмене возвращает Outcome=Deleted и не отличает «удалено частично/не удалено» от полного успеха: " +
                          "пользователь видит «Очищено», хотя файлы остались; при этом ветка корзины (:246-270) токен отмены " +
                          "не проверяет вовсе",
                "средняя");
        else
            Ok("отмена очистки не выдаёт ложный успех");
    }

    // ------------------------------------------------------------------ C13

    private static void C13_Junction()
    {
        string real = MakeDir("c13/real");
        MakeFile(Path.Combine(real, "a.bin"), 1000);
        MakeFile(Path.Combine(real, "b.bin"), 1000);
        string link = Path.Combine(_root, "c13", "link");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(10000);
            Console.WriteLine("    mklink: " + proc.StandardOutput.ReadToEnd().Trim());
        }
        if (!Directory.Exists(link))
        {
            Console.WriteLine("    junction создать не удалось — проверка пропущена");
            return;
        }

        Console.WriteLine($"    IsBlockedPath(junction) = {CleanupEngine.IsBlockedPath(link)}");
        CleanupSession s = Exec(Cat("c13", "c13", T(link)), recycle: false);
        int leftInReal = Directory.GetFiles(real).Length;
        Console.WriteLine($"    НАБЛЮДАЮ: очистка цели-ссылки -> {Describe(s)}; файлов в реальной папке осталось {leftInReal}; " +
                          $"ссылка цела: {Directory.Exists(link)}");
        Console.WriteLine("    ОЖИДАЮ  : цель-точка повторной обработки либо отклоняется, либо не приводит к удалению " +
                          "содержимого вне указанного пути");
        if (leftInReal == 0)
            Defect("D16", "CleanupEngine обрабатывает точку повторной обработки (junction), переданную как цель: IsBlockedPath " +
                          "проверяет только текст пути, поэтому удаление уходит в реальную папку за ссылкой, а ProcessDirectory " +
                          "для вложенных reparse-точек их как раз пропускает — правило непоследовательно",
                "средняя");
        try { Directory.Delete(link); } catch { }
    }

    // ------------------------------------------------------------------ C14

    private static void C14_NotReadyDrive()
    {
        string notReady = @"G:\";
        Console.WriteLine($"    Directory.Exists({notReady}) = {Directory.Exists(notReady)}");
        try
        {
            (long Size, long Count) rb = RecycleBinInfo.GetSize();
            Console.WriteLine($"    RecycleBinInfo.GetSize() на неготовом G: -> Size={rb.Size}, Count={rb.Count} (без исключения)");
            Ok("неготовый диск не ломает подсчёт корзины");
        }
        catch (Exception ex)
        {
            Defect("D17", $"RecycleBinInfo.GetSize() выбрасывает {ex.GetType().Name} при неготовом/съёмном диске: {ex.Message}",
                "средняя");
        }

        try
        {
            SpaceNode n = new DiskScanner().ScanAsync(notReady, new ScanOptions()).GetAwaiter().GetResult();
            Console.WriteLine($"    ScanAsync(неготовый G:) -> Size={n.Size}, Children={n.Children.Count}, FileCount={n.FileCount}");
            Ok("сканер не выбрасывает исключение на неготовом диске");
        }
        catch (Exception ex)
        {
            Defect("D18", $"DiskScanner.ScanAsync на неготовом диске выбрасывает {ex.GetType().Name}: {ex.Message}", "средняя");
        }

        try
        {
            SpaceNode n = new DiskScanner().ScanAsync(string.Empty, new ScanOptions()).GetAwaiter().GetResult();
            Console.WriteLine($"    ScanAsync(\"\") -> Size={n.Size}, Children={n.Children.Count}");
            Ok("пустой путь обрабатывается без исключения");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    ScanAsync(\"\") выбрасывает {ex.GetType().Name}: {ex.Message}");
            Ok("пустой путь приводит к понятному исключению (в UI путь всегда задан)");
        }
    }

    // ------------------------------------------------------------------ C15

    private static void C15_AccessDenied()
    {
        string tree = MakeDir("c15/tree");
        MakeFile(Path.Combine(tree, "ok1.bin"), 500);
        MakeFile(Path.Combine(tree, "ok2.bin"), 200);
        string locked = Path.Combine(tree, "locked");
        Directory.CreateDirectory(locked);
        MakeFile(Path.Combine(locked, "secret.bin"), 700);
        long expectedVisible = 700;

        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        if (!RunIcacls($"\"{locked}\" /deny \"{user}:(OI)(CI)(R)\""))
        {
            Console.WriteLine("    не удалось выставить запрет доступа — проверка пропущена");
            return;
        }

        try
        {
            try
            {
                int n = Directory.EnumerateFileSystemEntries(locked).Count();
                Console.WriteLine($"    запрет доступа не сработал: перечисление вернуло {n} элементов — проверка недостоверна");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    доступ к {Path.GetFileName(locked)} действительно закрыт: {ex.GetType().Name}");
            }

            SpaceNode node;
            try
            {
                node = new DiskScanner().ScanAsync(tree, new ScanOptions()).GetAwaiter().GetResult();
                Console.WriteLine($"    СКАНЕР с закрытой папкой внутри: Size={node.Size}, файлов {node.FileCount}, " +
                                  $"папок {node.FolderCount} (доступны {expectedVisible} байта/2 файла)");
                if (node.Size == expectedVisible)
                    Ok("закрытая на чтение папка не ломает обход: доступные ветки посчитаны, исключения нет " +
                       "(недоступные 700 байт в карту не попадают и никак не помечаются — ограничение, не дефект)");
                else
                    Defect("D20", $"DiskScanner при недоступной вложенной папке выдал {node.Size} байт вместо {expectedVisible} " +
                                  "доступных — сбой обхода затронул соседние ветки", "средняя");
            }
            catch (Exception ex)
            {
                Defect("D20", $"DiskScanner.ScanAsync выбрасывает {ex.GetType().Name} при недоступной вложенной папке " +
                              "(IgnoreInaccessible должен подавлять): " + ex.Message, "средняя");
                return;
            }

            try
            {
                (long Size, long Count) m = CleanupMeasurer.MeasureDirectory(tree);
                Console.WriteLine($"    MeasureDirectory с закрытой папкой: {m.Size}:{m.Count} (ожидалось {expectedVisible}:2)");
                if (m.Size != expectedVisible)
                    Defect("D21", $"CleanupMeasurer.MeasureDirectory при недоступной папке вернул {m.Size}:{m.Count} " +
                                  $"вместо {expectedVisible}:2", "низкая");
                else Ok("MeasureDirectory устойчив к недоступной папке");
            }
            catch (Exception ex)
            {
                Defect("D21", $"CleanupMeasurer.MeasureDirectory выбрасывает {ex.GetType().Name} при недоступной папке: " +
                              ex.Message, "средняя");
            }
        }
        finally
        {
            RunIcacls($"\"{locked}\" /remove:d \"{user}\"");
        }
    }

    // ------------------------------------------------------------------ C16

    private static void C16_DepthLimit()
    {
        DepthChainCheck(Path.Combine("c16", "plain", "chain"), slashVariant: false);
        DepthChainCheck("c16/slash/chain", slashVariant: true);
    }

    private static void DepthChainCheck(string relative, bool slashVariant)
    {
        string chain = MakeDir(relative);
        string cur = chain;
        long expected = 0;
        var levels = new List<(string Dir, string File)>();
        for (int i = 0; i < 40; i++)
        {
            cur = Path.Combine(cur, "L" + i);
            Directory.CreateDirectory(cur);
            string f = Path.Combine(cur, "f" + i + ".bin");
            MakeFile(f, 100);
            expected += 100;
            levels.Add((cur, f));
        }

        SpaceNode n = new DiskScanner().ScanAsync(chain, new ScanOptions()).GetAwaiter().GetResult();
        (long mdSize, long mdCount) = CleanupMeasurer.MeasureDirectory(chain);

        int brokenLevel = -1, brokenLen = 0, brokenGot = -1;
        for (int i = 0; i < levels.Count; i++)
        {
            (long ls, long lc) = CleanupMeasurer.MeasureDirectory(levels[i].Dir);
            if (brokenLevel < 0 && lc != 40 - i)
            {
                brokenLevel = i;
                brokenLen = levels[i].File.Length;
                brokenGot = (int)lc;
            }

            if (i >= 30)
                Console.WriteLine($"      L{i}: папка {levels[i].Dir.Length} симв., файл {levels[i].File.Length} симв. -> " +
                                  $"MeasureDirectory={ls}:{lc} (ожидалось {(40 - i) * 100}:{40 - i})");
        }

        SpaceNode deepest = n;
        while (deepest.Children.Count > 0)
            deepest = deepest.Children.OrderByDescending(x => x.Depth).First();
        Console.WriteLine($"      глубочайший узел: Depth={deepest.Depth}, Size={deepest.Size}, FileCount={deepest.FileCount}, " +
                          $"детей={deepest.Children.Count}");

        // второй триггер: ".." — \\?\ отключает и нормализацию относительных компонентов
        string dots = Path.Combine(levels[32].Dir, "..", "..", "L31");
        (long dotsSize, long dotsCount) = CleanupMeasurer.MeasureDirectory(dots);
        (long refSize, long refCount) = CleanupMeasurer.MeasureDirectory(levels[31].Dir);
        Console.WriteLine($"      путь с \"..\" ({dots.Length} симв.): MeasureDirectory={dotsSize}:{dotsCount}, " +
                          $"тот же путь без \"..\" ({levels[31].Dir.Length} симв.)={refSize}:{refCount}");
        if (dotsCount != refCount)
            Defect("D22b", "Paths.ToLong добавляет \\\\?\\ и тем самым отключает нормализацию пути ОС: компонент \"..\" " +
                           $"начинает восприниматься буквально, поэтому MeasureDirectory на пути с \"..\" ({dots.Length} симв.) " +
                           $"даёт {dotsSize}:{dotsCount} вместо {refSize}:{refCount} — потеря файлов и байтов без сообщения", "низкая");
        else
            Ok("путь с \"..\" измеряется так же, как нормализованный");

        Console.WriteLine($"    Цепочка \"{relative}\" (40 уровней × 100 байт = {expected}): скан -> " +
                          $"Size={n.Size}, файлов {n.FileCount}, папок {n.FolderCount}; MeasureDirectory(корень) -> {mdSize}:{mdCount}" +
                          (brokenLevel >= 0
                              ? $"; первое расхождение на L{brokenLevel}: файл {brokenLen} симв., MeasureDirectory={brokenGot} файлов вместо {40 - brokenLevel}"
                              : "; расхождений по уровням нет"));

        if (slashVariant)
        {
            if (brokenLevel >= 0 || mdCount != 40 || mdSize != expected)
                Defect("D22", "Paths.ToLong (Paths.cs:24-32) добавляет префикс \\\\?\\ не нормализуя прямые слэши: ОС для " +
                              "\\\\?\\-путей не выполняет никакой нормализации, поэтому путь вида \"C:/Games/Cache\" длиной " +
                              $"от 240 символов становится нерабочим — Directory/File API падают, MeasureDirectory молча " +
                              $"возвращает {mdSize}:{mdCount} вместо {expected}:40 (потеря байтов без сообщения)",
                    "низкая");
            else
                Ok("прямые слэши в длинном пути не ломают измерения");
        }
        else if (n.Size == expected && n.FileCount == 40 && brokenLevel < 0 && mdCount == 40 && mdSize == expected)
        {
            Ok("предел глубины и пути длиннее 260 символов обрабатываются без потери байтов " +
               "(глубокий узел измеряется через MeasureDirectory, которая включает \\\\?\\-префикс)");
        }
        else
        {
            Defect("D19", $"предел глубины теряет данные: скан {n.Size}/{n.FileCount} вместо {expected}/40, " +
                          $"MeasureDirectory {mdSize}:{mdCount} вместо {expected}:40", "средняя");
        }
    }

    // ------------------------------------------------------------------ C17

    private static void C17_ProcessFileReachable()
    {
        List<CleanupCategory> all = CleanupRules.BuildRecommended().Concat(CleanupRules.BuildAdvanced()).ToList();
        int fileTargets = 0, dirTargets = 0, markers = 0, missing = 0;
        foreach (CleanupCategory c in all)
        {
            foreach (CleanupTarget t in c.Targets)
            {
                string p = Paths.Expand(t.Path);
                if (p.StartsWith("::", StringComparison.Ordinal)) { markers++; continue; }
                if (File.Exists(p))
                {
                    fileTargets++;
                    Console.WriteLine($"    ЦЕЛЬ-ФАЙЛ: {c.Id} -> {p}");
                }
                else if (Directory.Exists(p)) dirTargets++;
                else missing++;
            }
        }

        Console.WriteLine($"    Всего правил: {all.Count}; целей-меток: {markers}, целей-папок: {dirTargets}, " +
                          $"целей-файлов: {fileTargets}, отсутствующих путей: {missing}");
        if (fileTargets == 0)
            Ok("через штатный набор правил CleanupEngine.ProcessFile недостижим (нет целей-файлов), поэтому дефект " +
               "безвозвратного удаления при отказе корзины сейчас скрытый — но контракт DeleteOptions.UseRecycleBin нарушен");
        else
            Console.WriteLine($"    ВНИМАНИЕ: {fileTargets} целей-файлов доходят до ProcessFile — дефект достижим через UI");
    }

    // ------------------------------------------------------------------ C18

    private static void C18_RecycleAccounting()
    {
        // Контроль учёта перемещённого в корзину — БЕЗ предшествующих вызовов корзины в этом процессе.
        string dir = MakeDir("c18/cache");
        MakeFile(Path.Combine(dir, "one.bin"), 4096);
        MakeFile(Path.Combine(dir, "two.bin"), 2048);

        string single = MakeFile(Path.Combine(MakeDir("c18"), "single.bin"), 1024);
        bool direct = CleanupEngine.SendToRecycleBin(single);
        Console.WriteLine($"    1) SendToRecycleBin(короткий абсолютный путь) = {direct}; файл исчез = {!File.Exists(single)}");

        long binBefore = RecycleBinInfo.GetSize().Count;
        CleanupSession s = Exec(Cat("c18", "c18", T(dir)), recycle: true);
        long binAfter = RecycleBinInfo.GetSize().Count;
        bool empty = Directory.GetFiles(dir).Length == 0;
        Console.WriteLine($"    2) ExecuteAsync(папка, UseRecycleBin=true): {Describe(s)}; папка пуста: {empty}; " +
                          $"элементов в корзине {binBefore} -> {binAfter}");
        if (s.MovedBytes == 6144 && s.FreedBytes == 0 && s.DeletedCount == 2 && empty)
            Ok("учёт перемещённого в корзину корректен: moved=6144, freed=0, count=2, папка пуста");
        else
            Console.WriteLine("    !! учёт перемещённого в корзину не сошёлся — разбор ниже");

        // 3) Независимый контроль: тот же файл через Microsoft.VisualBasic (SHFileOperation + FOF_ALLOWUNDO).
        string vb = MakeFile(Path.Combine(MakeDir("c18"), "vb.bin"), 512);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                vb,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            Console.WriteLine($"    3) Microsoft.VisualBasic.DeleteFile(SendToRecycleBin) -> файл исчез = {!File.Exists(vb)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    3) Microsoft.VisualBasic.DeleteFile(SendToRecycleBin) -> {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ C19

    private static void C19_BatchRecycleIsolated()
    {
        // Пакетный путь (SendManyToRecycleBin) — то, что используют ProcessDirectory/ProcessExplicitFiles.
        string dir = MakeDir("c19");
        string a1 = MakeFile(Path.Combine(dir, "a1.bin"), 1024);
        string b1 = MakeFile(Path.Combine(dir, "b1.bin"), 2048);

        long bin0 = RecycleBinInfo.GetSize().Count;
        IReadOnlyCollection<string> moved1 = CleanupEngine.SendManyToRecycleBin(new[] { a1, b1 });
        long bin1 = RecycleBinInfo.GetSize().Count;
        Console.WriteLine($"    1) ПЕРВЫЙ вызов SendManyToRecycleBin([a1,b1]) -> вернул {moved1.Count}; " +
                          $"a1 исчез = {!File.Exists(a1)}; b1 исчез = {!File.Exists(b1)}; корзина {bin0} -> {bin1}");

        string single = MakeFile(Path.Combine(dir, "single.bin"), 512);
        bool direct = CleanupEngine.SendToRecycleBin(single);
        Console.WriteLine($"    2) SendToRecycleBin(single) = {direct}; single исчез = {!File.Exists(single)}");

        string a2 = MakeFile(Path.Combine(dir, "a2.bin"), 1024);
        string b2 = MakeFile(Path.Combine(dir, "b2.bin"), 2048);
        long bin2 = RecycleBinInfo.GetSize().Count;
        IReadOnlyCollection<string> moved2 = CleanupEngine.SendManyToRecycleBin(new[] { a2, b2 });
        long bin3 = RecycleBinInfo.GetSize().Count;
        Console.WriteLine($"    3) ПОСЛЕ одиночного вызова SendManyToRecycleBin([a2,b2]) -> вернул {moved2.Count}; " +
                          $"a2 исчез = {!File.Exists(a2)}; b2 исчез = {!File.Exists(b2)}; корзина {bin2} -> {bin3}");

        if (moved1.Count == 2 && moved2.Count == 2)
            Ok("пакетное перемещение в корзину работает (SendManyToRecycleBin возвращает перемещённые пути)");
        else if (moved1.Count == 2 && moved2.Count != 2)
            Console.WriteLine("    ВЫВОД: одиночный вызов SendToRecycleBin перед пакетным ломает последующий пакетный вызов");
        else
            Console.WriteLine("    ВЫВОД: пакетный вызов SendManyToRecycleBin не срабатывает и сам по себе");
    }

    // ------------------------------------------------------------------ C20

    private static void C20_RecycleInsideEngine()
    {
        string dir = MakeDir("c20/cache");
        string f1 = MakeFile(Path.Combine(dir, "one.bin"), 4096);
        string f2 = MakeFile(Path.Combine(dir, "two.bin"), 2048);

        // 1) Повторяем цикл замера из ProcessDirectory (CleanupEngine.cs:213-244) вручную.
        var entries = Directory.EnumerateFileSystemEntries(dir).ToList();
        var candidates = new List<string>();
        int measureFailed = 0;
        foreach (string entry in entries)
        {
            try
            {
                var fi = new FileInfo(Paths.ToLong(entry));
                if (!fi.Exists) { Console.WriteLine($"    замер: {entry} -> не существует"); continue; }
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                candidates.Add(entry);
                Console.WriteLine($"    замер: {Path.GetFileName(entry)} len={fi.Length}");
            }
            catch (Exception ex)
            {
                measureFailed++;
                Console.WriteLine($"    замер УПАЛ: {Path.GetFileName(entry)} -> {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.WriteLine($"    кандидатов: {candidates.Count}, исключений при замере: {measureFailed}");

        // 2) Тот же вызов, но из контекста пула потоков — как внутри ExecuteAsync (Task.Run).
        IReadOnlyCollection<string> moved = Task.Run(() => CleanupEngine.SendManyToRecycleBin(candidates))
            .GetAwaiter().GetResult();
        Console.WriteLine($"    2) Task.Run(() => SendManyToRecycleBin({candidates.Count})) -> вернул {moved.Count}; " +
                          $"файлы исчезли: {!File.Exists(f1)}, {!File.Exists(f2)}");

        // 3) Полный путь движка на новой папке.
        string dir2 = MakeDir("c20/cache2");
        MakeFile(Path.Combine(dir2, "three.bin"), 4096);
        MakeFile(Path.Combine(dir2, "four.bin"), 2048);
        CleanupSession s = Exec(Cat("c20", "c20", T(dir2)), recycle: true);
        Console.WriteLine($"    3) ExecuteAsync(папка, UseRecycleBin=true): {Describe(s)}; " +
                          $"папка пуста: {Directory.GetFiles(dir2).Length == 0}");

        if (moved.Count == 2 && s.MovedBytes == 6144)
            Ok("пакетное перемещение и его учёт работают и из контекста движка");
        else if (moved.Count == 2 && s.MovedBytes != 6144)
            Defect("D20", "CleanupEngine.ProcessDirectory: пакетный вызов корзины сам по себе работает " +
                          "(SendManyToRecycleBin вернул пути), но через ExecuteAsync файлы не перемещаются", "высокая");
        else
            Console.WriteLine("    вывод: пакетный вызов не работает из контекста пула потоков");
    }

    // ------------------------------------------------------------------ C21

    private static void C21_RecycleFixture()
    {
        // A) Фикстура как в tools\SpaceSweeper.Verify\DeletionProbe: %TEMP%\SpaceSweeperProbe\<guid>\trash, 20 файлов по 1500 Б.
        string probeRoot = Path.Combine(Path.GetTempPath(), "SpaceSweeperProbe", Guid.NewGuid().ToString("N"));
        string trash = Path.Combine(probeRoot, "trash");
        Directory.CreateDirectory(trash);
        for (int i = 0; i < 20; i++)
        {
            byte[] data = new byte[1500];
            Random.Shared.NextBytes(data);
            File.WriteAllBytes(Path.Combine(trash, $"c{i}.tmp"), data);
        }
        CleanupSession a = Exec(Cat("c21-a", "c21-a", T(trash)), recycle: true);
        Console.WriteLine($"    A) фикстура DeletionProbe (20 файлов .tmp в %TEMP%\\SpaceSweeperProbe): {Describe(a)}; " +
                          $"папка пуста: {Directory.GetFiles(trash).Length == 0}");

        // B) Моя фикстура: песочница AuditProbe, 2 файла.
        string b1 = MakeDir("c21/cache");
        MakeFile(Path.Combine(b1, "one.bin"), 4096);
        MakeFile(Path.Combine(b1, "two.bin"), 2048);
        CleanupSession b = Exec(Cat("c21-b", "c21-b", T(b1)), recycle: true);
        Console.WriteLine($"    B) моя фикстура (2 файла .bin в %TEMP%\\SpaceSweeperAudit): {Describe(b)}; " +
                          $"папка пуста: {Directory.GetFiles(b1).Length == 0}");

        // C) То же, но после безвозвратного удаления (порядок как в DeletionProbe: сначала без корзины).
        string c1 = MakeDir("c21/pre");
        MakeFile(Path.Combine(c1, "p.bin"), 4096);
        CleanupSession pre = Exec(Cat("c21-pre", "c21-pre", T(c1)), recycle: false);
        Console.WriteLine($"    C0) предварительное безвозвратное удаление: {Describe(pre)}");
        string c2 = MakeDir("c21/cache2");
        MakeFile(Path.Combine(c2, "three.bin"), 4096);
        MakeFile(Path.Combine(c2, "four.bin"), 2048);
        CleanupSession c = Exec(Cat("c21-c", "c21-c", T(c2)), recycle: true);
        Console.WriteLine($"    C) recycle после безвозвратного удаления: {Describe(c)}; " +
                          $"папка пуста: {Directory.GetFiles(c2).Length == 0}");

        if (a.MovedBytes == 30000 && b.MovedBytes == 0)
            Console.WriteLine("    ВЫВОД: фикстура/путь важны — папка .tmp внутри %TEMP%\\SpaceSweeperProbe перемещается, " +
                              "а .bin внутри %TEMP%\\SpaceSweeperAudit нет");
        else if (a.MovedBytes == 0 && b.MovedBytes == 0 && c.MovedBytes > 0)
            Console.WriteLine("    ВЫВОД: важен порядок — после безвозвратного удаления корзина работает");
        else if (a.MovedBytes == 30000 && b.MovedBytes == 6144 && c.MovedBytes > 0)
            Ok("перемещение в корзину работает во всех вариантах (ранее наблюдавшиеся сбои не воспроизводятся)");
        else
            Console.WriteLine($"    ВЫВОД: несогласованно (A moved={a.MovedBytes}, B moved={b.MovedBytes}, C moved={c.MovedBytes}) — разбор ниже");

        try { Directory.Delete(probeRoot, true); } catch { }
    }

    // ------------------------------------------------------------------ C22

    private static void C22_RecycleMatrix()
    {
        // Матрица: корень песочницы (Audit/Probe) x расширение (.tmp/.bin) x количество (2/20).
        string probeBase = Path.Combine(Path.GetTempPath(), "SpaceSweeperProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probeBase);

        TryRecycle("Audit, .tmp, 2", Path.Combine(_root, "m1"), "f{i}.tmp", 2, 1500);
        TryRecycle("Audit, .bin, 2", Path.Combine(_root, "m2"), "f{i}.bin", 2, 1500);
        TryRecycle("Probe, .bin, 2", Path.Combine(probeBase, "m3"), "f{i}.bin", 2, 1500);
        TryRecycle("Probe, .tmp, 2", Path.Combine(probeBase, "m4"), "f{i}.tmp", 2, 1500);
        TryRecycle("Audit, .tmp, 20", Path.Combine(_root, "m5"), "f{i}.tmp", 20, 1500);
        TryRecycle("Audit, .bin, 20", Path.Combine(_root, "m6"), "f{i}.bin", 20, 1500);

        try { Directory.Delete(probeBase, true); } catch { }
    }

    private static void TryRecycle(string label, string dir, string pattern, int count, int bytes)
    {
        Directory.CreateDirectory(dir);
        for (int i = 0; i < count; i++)
        {
            byte[] data = new byte[bytes];
            Random.Shared.NextBytes(data);
            File.WriteAllBytes(Path.Combine(dir, pattern.Replace("{i}", i.ToString())), data);
        }

        CleanupSession s = Exec(Cat("matrix", "matrix", T(dir)), recycle: true);
        bool empty = Directory.GetFiles(dir).Length == 0;
        Console.WriteLine($"    {label,-18} -> moved={s.MovedBytes,6}, count={s.DeletedCount,2}, папка пуста: {empty,-5} " +
                          $"[{(s.MovedBytes > 0 ? "OK" : "СБОЙ")}]");
    }

    // ------------------------------------------------------------------ C23

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemDiag
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItemDiag ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItemDiag psi, uint hint, out int piOrder);
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationDiag
    {
        void Advise(IntPtr pfops, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(IntPtr popd);
        void SetProperties(IntPtr pproparray);
        void SetOwnerWindow(uint hwndOwner);
        void ApplyPropertiesToItem(IShellItemDiag psiItem);
        void ApplyPropertiesToItems(IntPtr punkItems);
        void RenameItem(IShellItemDiag psiItem, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszNewName);
        void RenameItems(IntPtr pUnkItems, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItemDiag psiItem, IShellItemDiag psiDestinationFolder, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszNewName);
        void MoveItems(IntPtr punkItems, IShellItemDiag psiDestinationFolder);
        void CopyItem(IShellItemDiag psiItem, IShellItemDiag psiDestinationFolder, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszCopyName);
        void CopyItems(IntPtr punkItems, IShellItemDiag psiDestinationFolder);
        void DeleteItem(IShellItemDiag psiItem, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string? pszDeleteName);
        void DeleteItems(IntPtr punkItems);
        void NewItem(IShellItemDiag psiDestinationFolder, uint dwFileAttributes,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszName,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string pszTemplateName);
        void PerformOperations();
        void GetAnyOperationsAborted(out bool pfAnyOperationsAborted);
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "SHCreateItemFromParsingName")]
    private static extern int SHCreateItemFromParsingNameDiag(string pszPath, IntPtr pbc, ref Guid riid,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out IShellItemDiag ppv);

    /// <summary>Диагностический повтор кода SendManyToRecycleBinSta с печатью HRESULT.</summary>
    private static void DiagRecycle(IReadOnlyList<string> paths, string label)
    {
        var sb = new StringBuilder();
        var thread = new Thread(() =>
        {
            sb.AppendLine($"      [diag] apartment={Thread.CurrentThread.GetApartmentState()}");
            try
            {
                var items = new List<IShellItemDiag>();
                foreach (string p in paths)
                {
                    Guid riid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    int hr = SHCreateItemFromParsingNameDiag(p, IntPtr.Zero, ref riid, out IShellItemDiag item);
                    sb.AppendLine($"      [diag] SHCreateItem({Path.GetFileName(p)}) hr=0x{hr:X8} item={(item is null ? "null" : "ok")}");
                    if (hr == 0 && item is not null) items.Add(item);
                }

                Type? clsid = Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"));
                sb.AppendLine($"      [diag] CLSID FileOperation -> {(clsid is null ? "null" : clsid.ToString())}");
                var op = (IFileOperationDiag)Activator.CreateInstance(clsid!)!;
                sb.AppendLine("      [diag] IFileOperation создан");
                op.SetOperationFlags(0x0040 | 0x0010 | 0x0004 | 0x0400);
                foreach (IShellItemDiag it in items) op.DeleteItem(it, null);
                sb.AppendLine($"      [diag] поставлено в очередь: {items.Count}");
                op.PerformOperations();
                op.GetAnyOperationsAborted(out bool aborted);
                sb.AppendLine($"      [diag] PerformOperations завершён, aborted={aborted}");
                System.Runtime.InteropServices.Marshal.ReleaseComObject(op);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"      [diag] ИСКЛЮЧЕНИЕ {ex.GetType().Name}: {ex.Message} (hr=0x{ex.HResult:X8})");
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60));
        Console.WriteLine($"    {label}: файлы исчезли = {paths.Select(p => !File.Exists(p) && !Directory.Exists(p)).Count(x => x)}/{paths.Count}");
        Console.Write(sb.ToString());
    }

    private static void C23_RecycleDiagnostics()
    {
        for (int iter = 1; iter <= 4; iter++)
        {
            string dirDiag = MakeDir($"c23/diag{iter}");
            string d1 = MakeFile(Path.Combine(dirDiag, "d1.bin"), 1500);
            string d2 = MakeFile(Path.Combine(dirDiag, "d2.bin"), 1500);
            DiagRecycle(new[] { d1, d2 }, $"итерация {iter}: диагностический повтор кода движка");

            string dirEng = MakeDir($"c23/eng{iter}");
            string e1 = MakeFile(Path.Combine(dirEng, "e1.bin"), 1500);
            string e2 = MakeFile(Path.Combine(dirEng, "e2.bin"), 1500);
            IReadOnlyCollection<string> moved = CleanupEngine.SendManyToRecycleBin(new[] { e1, e2 });
            Console.WriteLine($"    итерация {iter}: CleanupEngine.SendManyToRecycleBin -> {moved.Count}/2, " +
                              $"e1 исчез = {!File.Exists(e1)}");
            Console.WriteLine();
        }
    }

    // ------------------------------------------------------------------ cleanup

    private static void CleanupSandbox()
    {
        try
        {
            Directory.SetCurrentDirectory(_cwd);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            Console.WriteLine($"sandbox удалён: {_root}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"sandbox не удалён ({ex.GetType().Name}: {ex.Message}) — удалите вручную: {_root}");
        }
    }
}

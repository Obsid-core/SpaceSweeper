using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Tests;

/// <summary>
/// Тесты исправлений ядра итерации 1 (реестр дефектов: C-01, C-02, C-04, C-05, C-03).
/// Тесты, помеченные в отчёте как «падал до исправления», воспроизводят дефект на
/// неизменённом коде — доказательства в reports\raw\iter1-core-*.txt.
/// </summary>
public class CoreFixTests
{
    private static readonly DeleteOptions Permanent = new() { UseRecycleBin = false };
    private static readonly DeleteOptions ToRecycleBin = new() { UseRecycleBin = true };

    private static CleanupCategory Single(string id, string path, IEnumerable<string>? files = null)
    {
        var category = new CleanupCategory
        {
            Id = id,
            Title = id,
            Description = "тестовая категория",
            Recommended = true,
            IsSelected = true
        };

        var target = new CleanupTarget { Path = path, DisplayName = id };
        if (files is not null) target.FilePaths = files.ToList();
        category.Targets.Add(target);
        return category;
    }

    private static async Task<CleanupSession> RunAsync(CleanupCategory category, DeleteOptions options,
        CancellationToken token = default)
    {
        var engine = new CleanupEngine(new AppLog());
        return await engine.ExecuteAsync(new[] { category }, options, token);
    }

    private static CleanupResult OnlyResult(CleanupSession session) =>
        Assert.Single(Assert.Single(session.Reports).Results);

    // ------------------------------------------------------------------ C-01

    [Fact]
    public async Task C01_marker_target_with_file_list_deletes_exactly_those_files()
    {
        using var tree = new TempTree();
        string victim = tree.AddFile("large/victim.bin", 4096);
        string other = tree.AddFile("keep/other.bin", 1024);

        // «Большие файлы» получают путь-маркер и список файлов из измерения.
        CleanupSession session = await RunAsync(Single("large-files", "::largefiles", new[] { victim }), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Deleted, result.Outcome);
        Assert.Equal(4096, result.FreedBytes);
        Assert.False(File.Exists(victim));
        Assert.True(File.Exists(other), "посторонний файл не должен пострадать");
        Assert.Equal(0, session.FailedCount);
        Assert.Equal(4096, session.FreedBytes);
    }

    [Fact]
    public async Task C01_control_real_path_still_deletes_folder_contents()
    {
        using var tree = new TempTree();
        string dir = tree.AddEmptyDirectory("cache");
        string file = tree.AddFile(@"cache\a.bin", 2048);

        CleanupSession session = await RunAsync(Single("cache", dir), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Deleted, result.Outcome);
        Assert.Equal(2048, result.FreedBytes);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task C01_marker_target_without_file_list_is_skipped_with_reason()
    {
        CleanupSession session = await RunAsync(Single("large-files", "::largefiles"), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Skipped, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Error), "причина пропуска должна быть видна пользователю");
        Assert.Equal(1, session.FailedCount);
        Assert.Equal(0, session.FreedBytes);
    }

    [Fact]
    public async Task C01_measured_file_list_cannot_bypass_protection()
    {
        using var tree = new TempTree();
        // Путь лишь похож на защищённый (подстрока Windows\System32), но лежит в песочнице:
        // так проверяется защита списка файлов без риска для настоящего System32.
        string blockedLooking = tree.AddFile(@"Windows\System32\fake-protected.bin", 2048);
        Assert.True(CleanupEngine.IsBlockedPath(blockedLooking));

        CleanupSession session = await RunAsync(
            Single("large-files", "::largefiles", new[] { blockedLooking }), Permanent);

        Assert.True(File.Exists(blockedLooking), "защищённый путь нельзя удалить даже из измеренного списка");
        Assert.Equal(0, session.FreedBytes);
        Assert.Equal(1, session.FailedCount);
        Assert.NotEqual(CleanupOutcome.Deleted, OnlyResult(session).Outcome);
    }

    [Fact]
    public async Task C01_system_directory_target_stays_protected()
    {
        string system32 = Environment.SystemDirectory; // C:\Windows\System32
        Assert.True(CleanupEngine.IsBlockedPath(system32));

        CleanupSession session = await RunAsync(Single("system", system32), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Protected, result.Outcome);
        Assert.Equal(0, session.FreedBytes);
        Assert.Equal(1, session.ProtectedCount);
        Assert.True(Directory.Exists(system32), "системный каталог должен остаться на месте");
    }

    // ------------------------------------------------------------------ C-02

    [Fact]
    public async Task C02_recycle_failure_does_not_delete_file_permanently()
    {
        using var tree = new TempTree();
        // Обратные слэши обязательны: оболочка Windows отвергает смешанные «/» в пути (E_INVALIDARG).
        string file = tree.AddFile(@"cache\victim.bin", 8192);

        // Префикс \\?\ оболочка Windows не принимает: воспроизводим отказ перемещения в корзину.
        string prefixed = @"\\?\" + file;
        Assert.True(File.Exists(prefixed));
        Assert.False(CleanupEngine.SendToRecycleBin(prefixed), "оболочка должна отказать на таком пути");

        CleanupSession session = await RunAsync(Single("cache", prefixed), ToRecycleBin);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Failed, result.Outcome);
        Assert.Equal(0, result.FreedBytes);
        Assert.Equal(0, result.MovedBytes);
        Assert.True(File.Exists(prefixed), "пользователь выбрал корзину: файл обязан остаться на диске");
        Assert.Equal(1, session.FailedCount);
    }

    [Fact]
    public async Task C02_control_working_recycle_bin_still_moves_file()
    {
        using var tree = new TempTree();
        string file = tree.AddFile(@"cache\moved.bin", 6144);

        CleanupSession session = await RunAsync(Single("cache", file), ToRecycleBin);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.MovedToRecycleBin, result.Outcome);
        Assert.Equal(6144, result.MovedBytes);
        Assert.Equal(0, result.FreedBytes);
        Assert.False(File.Exists(file));
        Assert.Equal(0, session.FailedCount);
    }

    // ------------------------------------------------------------------ C-04

    [Fact]
    public async Task C04_cancel_before_start_reports_nothing()
    {
        using var tree = new TempTree();
        string file = tree.AddFile("cache/a.bin", 1024);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        CleanupSession session = await RunAsync(Single("cache", tree.Root), Permanent, cts.Token);

        Assert.Empty(session.Reports);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task C04_cancel_during_deletion_is_reported_as_failure_with_real_count()
    {
        using var tree = new TempTree();
        string dir = tree.AddEmptyDirectory("bulk");
        const int total = 4000;
        const int size = 8;
        for (int i = 0; i < total; i++)
            File.WriteAllBytes(Path.Combine(dir, $"f{i}.bin"), new byte[size]);

        Assert.Equal(total, Directory.GetFiles(dir).Length);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        CleanupSession session = await RunAsync(Single("bulk", dir), Permanent, cts.Token);

        Assert.True(cts.IsCancellationRequested);

        CleanupResult result = OnlyResult(session);
        int remaining = Directory.GetFiles(dir).Length;

        Assert.True(remaining > 0, $"отмена должна была прервать удаление, осталось файлов: {remaining}");
        Assert.Equal(CleanupOutcome.Failed, result.Outcome);
        Assert.Contains("прерван", result.Error ?? string.Empty);
        Assert.Equal(total - remaining, result.DeletedCount);          // счётчик = фактически удалённому
        Assert.Equal((total - remaining) * (long)size, result.FreedBytes);
        Assert.Equal(0, session.FreedBytes);                            // неуспешный результат не идёт в итог
    }

    // ------------------------------------------------------------------ C-05

    /// <summary>
    /// Инъекция отказа для обратной проверки (t28, N-2): если переменная окружения задана,
    /// junction намеренно не создаётся. Тест обязан покраснеть с явной причиной — этим
    /// доказывается, что «зелёный без созданной ссылки» невозможен.
    /// </summary>
    private const string BreakJunctionVariable = "SPACESWEEPER_TEST_BREAK_JUNCTION";

    [Fact]
    public async Task C05_junction_target_is_refused_and_real_folder_stays()
    {
        using var tree = new TempTree();
        string real = tree.AddEmptyDirectory("real");
        string inner = Path.Combine(real, "inner.bin");
        File.WriteAllBytes(inner, new byte[2000]);
        string link = Path.Combine(tree.Root, "link");

        // t28 (N-2): раньше при неудаче mklink тест молча выходил и числился зелёным, ничего не проверив.
        // Теперь отсутствие ссылки — это провал с причиной: «пустой» зелёный результат недопустим.
        string? junctionFailure = CreateJunctionOrFail(link, real);
        if (junctionFailure is not null)
            Assert.Fail(junctionFailure);

        Assert.True(Directory.Exists(link));
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));

        CleanupSession session = await RunAsync(Single("junction", link), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.True(result.Outcome is CleanupOutcome.Protected or CleanupOutcome.Failed);
        Assert.False(string.IsNullOrWhiteSpace(result.Error), "причина отказа должна быть в отчёте");
        Assert.Equal(0, session.FreedBytes);
        Assert.True(File.Exists(inner), "содержимое реальной папки за ссылкой должно остаться");
        Assert.True(Directory.Exists(link), "сама ссылка должна остаться");
    }

    // ------------------------------------------------------- суммы и доли (реестр §4.2)

    [Fact]
    public async Task Sums_categories_cover_scanned_total_and_shares_are_complete()
    {
        using var tree = new TempTree();
        tree.AddFile(@"Documents\report.bin", 3000);
        tree.AddFile(@"Documents\sub\deep.bin", 1500);
        tree.AddFile(@"Pictures\photo.bin", 2500);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });
        DiskScanner.ComputeFractions(root);

        // Классификация в этой задаче не меняется (её владелец — perf-engineer), поэтому
        // категории проставляются явно: проверяется арифметика SumByCategory, а не угадывание.
        SetSubtreeCategory(root, "Documents", SpaceCategory.Documents);
        SetSubtreeCategory(root, "Pictures", SpaceCategory.Pictures);

        Dictionary<SpaceCategory, long> byCategory = SpaceAnalyzer.SumByCategory(root);

        Assert.Equal(new Dictionary<SpaceCategory, long>
        {
            [SpaceCategory.Documents] = 4500,
            [SpaceCategory.Pictures] = 2500
        }, byCategory);

        // Каждый просканированный байт отнесён ровно к одной категории, доли дают 100%.
        Assert.Equal(root.Size, byCategory.Values.Sum());
        Assert.Equal(1.0, byCategory.Values.Sum(v => (double)v / root.Size), 9);
        Assert.Equal(1.0, root.Children.Sum(c => c.SizeFraction), 9);
    }

    // было: Sums_root_level_files_stay_outside_categories_deferred_D04 — переписан на правильное поведение (t24).
    [Fact]
    public async Task Sums_root_level_files_go_to_Other_and_cover_the_whole_tree_D04()
    {
        using var tree = new TempTree();
        const long rootFileSize = 1000;
        tree.AddFile("root-file.bin", (int)rootFileSize);
        tree.AddFile(@"Documents\inner.bin", 3000);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });
        SetSubtreeCategory(root, "Documents", SpaceCategory.Documents);

        Dictionary<SpaceCategory, long> byCategory = SpaceAnalyzer.SumByCategory(root);

        // Реестр, §6: D-04 (CORE-D7) исправлен. Файл прямо в корне сканирования больше не теряется:
        // он попадает в явное «Прочее», поэтому сумма категорий равна объёму дерева, а доли дают 100%.
        Assert.Equal(root.Size, byCategory.Values.Sum());
        Assert.Equal(rootFileSize, byCategory[SpaceCategory.Other]);
        Assert.Equal(3000, byCategory[SpaceCategory.Documents]);
        Assert.Equal(1.0, byCategory.Values.Sum(v => (double)v / root.Size), 9);
    }

    [Fact]
    public async Task Sums_root_files_do_not_double_count_nested_games_and_caches_D04()
    {
        using var tree = new TempTree();
        // Корень: два файла мимо категорий + папки игр, кэшей и документов.
        tree.AddFile("image.iso", 7_000);
        tree.AddFile("backup.zip", 3_000);
        tree.AddFile(@"Games\SteamLibrary\steamapps\common\Big Game\data.pak", 11_000);
        tree.AddFile(@"Users\Test\AppData\Local\Temp\junk.tmp", 5_000);
        tree.AddFile(@"Documents\report.bin", 2_000);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });
        SetSubtreeCategory(root, "Games", SpaceCategory.Games);
        SetSubtreeCategory(root, "Users", SpaceCategory.Caches);
        SetSubtreeCategory(root, "Documents", SpaceCategory.Documents);

        Dictionary<SpaceCategory, long> byCategory = SpaceAnalyzer.SumByCategory(root);

        // 1) каждый байт дерева отнесён ровно к одной категории;
        Assert.Equal(root.Size, byCategory.Values.Sum());
        // 2) вложенные узлы не изменились: игры, кэши и документы считаются по своим папкам;
        Assert.Equal(11_000, byCategory[SpaceCategory.Games]);
        Assert.Equal(5_000, byCategory[SpaceCategory.Caches]);
        Assert.Equal(2_000, byCategory[SpaceCategory.Documents]);
        // 3) в «Прочее» попали только файлы корня — без дублей и без чужих байтов.
        Assert.Equal(10_000, byCategory[SpaceCategory.Other]);
        Assert.Equal(1.0, byCategory.Values.Sum(v => (double)v / root.Size), 9);
    }

    /// <summary>Проставляет категорию всем каталогам поддерева указанной папки первого уровня.</summary>
    private static void SetSubtreeCategory(SpaceNode root, string folderName, SpaceCategory category)
    {
        SpaceNode top = root.Children.Single(c => c.Name == folderName);
        var stack = new Stack<SpaceNode>();
        stack.Push(top);

        while (stack.Count > 0)
        {
            SpaceNode node = stack.Pop();
            if (!node.IsDirectory) continue;
            node.Category = category;
            foreach (SpaceNode child in node.Children) stack.Push(child);
        }
    }

    // ---- C-03: «Старые загрузки» измеряются по реальной папке, а не по маркеру «::olddownloads» ----

    [Fact]
    public void Large_files_measurement_skips_launcher_and_catalog_game_directories()
    {
        using var tree = new TempTree();
        tree.AddFile("SteamLibrary/SteamApps/common/Title/game.pak", 4096);
        tree.AddFile("SteamLibrary/SteamApps/workshop/mod.pack", 4096);
        tree.AddFile("Riot Games/Title/game.ucas", 4096);
        string catalogFile = tree.AddFile("CustomLibrary/InstalledTitle/game.bin", 4096);
        string archive = tree.AddFile("Downloads/game-backup.zip", 2048);
        string other = tree.AddFile("SteamApps Backup/recording.mkv", 1024);
        tree.AddFile("Downloads/small.bin", 8);
        var target = new CleanupTarget { Path = "::largefiles", DisplayName = "Большие файлы" };

        new CleanupMeasurer().MeasureLargeFiles(target, new[] { tree.Root },
            new[] { Path.GetDirectoryName(catalogFile)!.ToUpperInvariant() + "\\" }, minimumSize: 1024);

        Assert.Equal(new[] { Path.GetFullPath(archive), Path.GetFullPath(other) }, target.FilePaths);
        Assert.Equal(3072, target.Size);
        Assert.Equal(2, target.ItemCount);
    }

    [Fact]
    public void C03_old_downloads_measurement_finds_file_older_than_30_days()
    {
        using var tree = new TempTree();
        string oldFile = tree.AddFile("old-setup.exe", 4096);
        string freshFile = tree.AddFile("fresh-setup.exe", 2048);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-60));

        var target = new CleanupTarget { Path = "::olddownloads", DisplayName = "Старые загрузки" };
        var measurer = new CleanupMeasurer();

        measurer.MeasureOldDownloads(target, tree.Root);

        Assert.True(target.Exists);
        Assert.Equal(4096, target.Size);
        Assert.Equal(1, target.ItemCount);
        Assert.Equal(new[] { oldFile }, target.FilePaths);
        Assert.DoesNotContain(freshFile, target.FilePaths);
        Assert.Contains(tree.Root, target.Note);
    }

    [Fact]
    public void C03_old_downloads_measurement_is_empty_without_old_files()
    {
        using var tree = new TempTree();
        tree.AddFile("fresh-setup.exe", 2048);

        var target = new CleanupTarget { Path = "::olddownloads", DisplayName = "Старые загрузки" };
        new CleanupMeasurer().MeasureOldDownloads(target, tree.Root);

        Assert.False(target.Exists);
        Assert.Equal(0, target.Size);
        Assert.Equal(0, target.ItemCount);
        Assert.Empty(target.FilePaths);
    }

    [Fact]
    public async Task C03_old_downloads_are_deleted_end_to_end_via_marker_target()
    {
        using var tree = new TempTree();
        string oldFile = tree.AddFile("old-setup.exe", 8192);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-45));

        var target = new CleanupTarget { Path = "::olddownloads", DisplayName = "Старые загрузки" };
        new CleanupMeasurer().MeasureOldDownloads(target, tree.Root);
        Assert.Equal(1, target.ItemCount);

        // Маркерный путь + список из измерения: движок должен удалить ровно найденный файл.
        CleanupSession session = await RunAsync(Single("old-downloads", "::olddownloads", target.FilePaths), Permanent);

        CleanupResult result = OnlyResult(session);
        Assert.Equal(CleanupOutcome.Deleted, result.Outcome);
        Assert.Equal(8192, result.FreedBytes);
        Assert.False(File.Exists(oldFile));
        Assert.Equal(8192, session.FreedBytes);
    }

    /// <summary>
    /// Проверка публичного пути: маркер «::olddownloads» обязан превратиться в реальную
    /// папку «Загрузки». До исправления измерение шло по строке-маркеру и оставляло Note пустым.
    /// </summary>
    [Fact]
    public void C03_public_marker_target_resolves_real_downloads_folder()
    {
        string folder = CleanupMeasurer.ResolveDownloadsFolder();
        Assert.False(string.IsNullOrWhiteSpace(folder));

        var target = new CleanupTarget { Path = "::olddownloads", DisplayName = "Старые загрузки" };
        new CleanupMeasurer().MeasureTarget(target);

        Assert.False(string.IsNullOrEmpty(target.Note));
        Assert.Contains("Папк", target.Note);
        if (Directory.Exists(folder)) Assert.Contains(folder, target.Note);
    }

    /// <summary>
    /// Создаёт junction и возвращает null при успехе, иначе — текст причины для <see cref="Assert.Fail(string)"/>.
    /// Скрытый <c>false</c> здесь недопустим: тест C-05 обязан либо проверить защиту, либо явно упасть (t28, N-2).
    /// </summary>
    private static string? CreateJunctionOrFail(string link, string target)
    {
        bool injectFault = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BreakJunctionVariable));
        string arguments = injectFault
            ? "/c rem инъекция отказа: junction намеренно не создаётся"
            : $"/c mklink /J \"{link}\" \"{target}\"";

        string stdout;
        string stderr;
        int exitCode = -1;

        try
        {
            var psi = new ProcessStartInfo("cmd.exe", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process? process = Process.Start(psi);
            if (process is null)
                return $"не удалось запустить cmd.exe для создания junction «{link}»: Process.Start вернул null";

            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(10_000))
                return $"cmd.exe не завершился за 10 с при создании junction «{link}» → «{target}»";
            exitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            return $"исключение при создании junction «{link}» → «{target}»: {ex.GetType().Name}: {ex.Message}";
        }

        bool exists = Directory.Exists(link);
        bool isReparsePoint = exists && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
        if (exists && isReparsePoint)
            return null;

        string hint = injectFault
            ? $"включена инъекция отказа через {BreakJunctionVariable}"
            : $"junction требует NTFS и прав на запись в «{Path.GetDirectoryName(link)}»";
        return $"junction «{link}» → «{target}» не создан (exit={exitCode}, существует={exists}, reparse={isReparsePoint}); " +
               $"stdout: {stdout.Trim()}; stderr: {stderr.Trim()}; {hint}";
    }
}

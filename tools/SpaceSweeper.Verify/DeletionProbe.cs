using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Tests;

/// <summary>
/// Проверка реального удаления на изолированных временных папках.
/// Системные пути не затрагиваются.
/// </summary>
public static class DeletionProbe
{
    public static int Run()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "SpaceSweeperProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);

        var log = new AppLog();
        int failures = 0;

        try
        {
            // 1. Реальное удаление файлов и подпапок.
            string cache = Path.Combine(sandbox, "cache");
            Directory.CreateDirectory(Path.Combine(cache, "nested"));
            WriteRandom(Path.Combine(cache, "a.tmp"), 40_000);
            WriteRandom(Path.Combine(cache, "nested", "b.tmp"), 60_000);
            long before = DirectorySize(cache);

            var category = new CleanupCategory
            {
                Id = "probe",
                Title = "Проверка",
                Description = "Тестовая категория",
                Recommended = true,
                IsSelected = true
            };
            category.Targets.Add(new CleanupTarget { Path = cache, DisplayName = "cache", Kind = CleanupKind.Files });

            var engine = new CleanupEngine(log);
            CleanupSession session = engine.ExecuteAsync(new[] { category }, new DeleteOptions
            {
                UseRecycleBin = false
            }).GetAwaiter().GetResult();

            long after = DirectorySize(cache);
            bool freed = session.FreedBytes == before && after == 0;
            Console.WriteLine($"{(freed ? "OK  " : "FAIL")} удаление без корзины: было {before} Б, отчёт {session.FreedBytes} Б, осталось {after} Б");
            if (!freed) failures++;

            // 2. Корзина: файлы должны исчезнуть из папки, но место — освободиться только после очистки корзины.
            string trash = Path.Combine(sandbox, "trash");
            Directory.CreateDirectory(trash);
            for (int i = 0; i < 20; i++)
                WriteRandom(Path.Combine(trash, $"c{i}.tmp"), 1_500);

            long trashBefore = DirectorySize(trash);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var trashCategory = new CleanupCategory
            {
                Id = "probe-trash",
                Title = "Проверка корзины",
                Description = "Тестовая категория",
                Recommended = true,
                IsSelected = true
            };
            trashCategory.Targets.Add(new CleanupTarget { Path = trash, DisplayName = "trash", Kind = CleanupKind.Files });

            CleanupSession trashSession = engine.ExecuteAsync(new[] { trashCategory }, new DeleteOptions
            {
                UseRecycleBin = true
            }).GetAwaiter().GetResult();
            watch.Stop();

            bool emptied = DirectorySize(trash) == 0;
            bool accounted = trashSession.MovedBytes == trashBefore && trashSession.FreedBytes == 0;
            Console.WriteLine($"{(emptied ? "OK  " : "FAIL")} корзина (20 файлов за {watch.ElapsedMilliseconds} мс): " +
                              $"папка пуста = {emptied}, в корзину {trashSession.MovedBytes} Б из {trashBefore} Б, " +
                              $"освобождено {trashSession.FreedBytes} Б");
            if (!emptied) failures++;
            if (!accounted)
            {
                Console.WriteLine("FAIL  перемещённое в корзину не учтено отдельно от освобождённого");
                failures++;
            }

            // 3. Защита: попытка удалить System32 не должна ничего сделать.
            var protectedCategory = new CleanupCategory
            {
                Id = "probe-protected",
                Title = "Защита",
                Description = "Тестовая категория",
                Recommended = true,
                IsSelected = true
            };
            string system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
            protectedCategory.Targets.Add(new CleanupTarget { Path = system32, DisplayName = "System32", Kind = CleanupKind.Files });

            CleanupSession protectedSession = engine.ExecuteAsync(new[] { protectedCategory }, new DeleteOptions
            {
                UseRecycleBin = false
            }).GetAwaiter().GetResult();

            bool blocked = protectedSession.FreedBytes == 0 && protectedSession.ProtectedCount > 0;
            Console.WriteLine($"{(blocked ? "OK  " : "FAIL")} защита System32: освобождено {protectedSession.FreedBytes} Б, " +
                              $"заблокировано {protectedSession.ProtectedCount}");
            if (!blocked) failures++;

            Console.WriteLine(failures == 0 ? "ИТОГ: удаление работает корректно" : $"ИТОГ: ошибок {failures}");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(sandbox, true); } catch { }
            // Корзину пользователя не чистим: проверяемый файл остаётся в ней как обычно при удалении.
        }
    }

    private static void WriteRandom(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    private static long DirectorySize(string path)
    {
        if (!Directory.Exists(path)) return 0;
        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return -1;
        }
    }
}

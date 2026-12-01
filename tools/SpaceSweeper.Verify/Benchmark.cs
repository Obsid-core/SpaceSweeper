using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Verify;

/// <summary>
/// Замеряет по фазам всё, что приложение делает после сканирования.
/// Зависание интерфейса означает, что какая-то фаза слишком долго работает на потоке UI.
/// </summary>
public static class Benchmark
{
    public static async Task<int> RunAsync(string root)
    {
        if (!Directory.Exists(root))
        {
            Console.WriteLine($"Путь не найден: {root}");
            return 2;
        }

        var scanner = new DiskScanner();
        var total = Stopwatch.StartNew();

        var phase = Stopwatch.StartNew();
        SpaceNode tree = await scanner.ScanAsync(root, new ScanOptions());
        Console.WriteLine($"{phase.ElapsedMilliseconds,7} мс  сканирование        (узлов {Count(tree):N0})");

        var catalog = new AppCatalog();
        phase.Restart();
        await catalog.BuildAsync();
        Console.WriteLine($"{phase.ElapsedMilliseconds,7} мс  каталог игр/программ (игр {catalog.Games.Count})");

        var analyzer = new SpaceAnalyzer(catalog);
        phase.Restart();
        analyzer.IndexCatalog();
        Console.WriteLine($"{phase.ElapsedMilliseconds,7} мс  индекс каталога");

        phase.Restart();
        analyzer.Classify(tree);
        Console.WriteLine($"{phase.ElapsedMilliseconds,7} мс  классификация       (в приложении — в фоне, Task.Run)");

        phase.Restart();
        DiskScanner.ComputeFractions(tree);
        Console.WriteLine($"{phase.ElapsedMilliseconds,7} мс  пересчёт долей      (в приложении — один раз, внутри сканирования)");

        phase.Restart();
        var topItems = new List<SpaceNode>();
        for (int i = 0; i < 10; i++) topItems = SpaceAnalyzer.TopItems(tree, null, 60);
        Console.WriteLine($"{phase.ElapsedMilliseconds / 10.0,7:0.0} мс  топ-60 (среднее из 10, найдено {topItems.Count})");

        phase.Restart();
        for (int i = 0; i < 10; i++) SpaceAnalyzer.SumByCategory(tree);
        Console.WriteLine($"{phase.ElapsedMilliseconds / 10.0,7:0.0} мс  суммы категорий (среднее из 10)");

        phase.Restart();
        var gamePaths = catalog.Games.Select(g => Paths.Normalize(g.InstallPath)).Where(p => p.Length > 0).ToList();
        for (int i = 0; i < 10; i++) SpaceAnalyzer.CollectMatchingSizes(tree, gamePaths);
        Console.WriteLine($"{phase.ElapsedMilliseconds / 10.0,7:0.0} мс  размеры игр (среднее из 10)");

        phase.Restart();
        for (int i = 0; i < 3; i++) analyzer.Classify(tree);
        Console.WriteLine($"{phase.ElapsedMilliseconds / 3.0,7:0.0} мс  классификация (среднее из 3)");

        total.Stop();
        Console.WriteLine($"{total.ElapsedMilliseconds,7} мс  ИТОГО после сканирования");
        Console.WriteLine();

        // Блокировку потока интерфейса этот стенд не измеряет: фазы последовательно
        // выполняются в одном потоке. Зависания ловит сторож приложения и пишет их
        // в %LOCALAPPDATA%\SpaceSweeper\operations.jsonl как записи ui-stall.
        return 0;
    }

    private static long Count(SpaceNode root)
    {
        long count = 0;
        var stack = new Stack<SpaceNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            SpaceNode node = stack.Pop();
            count++;
            foreach (SpaceNode child in node.Children) stack.Push(child);
        }

        return count;
    }
}

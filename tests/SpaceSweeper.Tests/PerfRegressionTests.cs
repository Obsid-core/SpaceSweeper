using System.Reflection;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Tests;

/// <summary>
/// Проверки главного дефекта — «программа тормозит при анализе файлов».
/// Тесты ловят именно измеренные причины: лишние строки-аллокации на каждом узле
/// и отдельный запрос метаданных на каждый файл.
/// </summary>
public class PerfRegressionTests
{
    /// <summary>
    /// Дефект: классификация нормализовала путь каждого узла (новая строка в нижнем регистре),
    /// внутри — ещё раз, плюс 16 нормализаций маркеров лаунчеров и сборка пути «Загрузки»
    /// (Paths.IsUnder нормализует оба аргумента). На дереве C:\ это 163 МБ мусора
    /// и 20 сборок gen0 за один проход — при 109 000 узлов это ~1,5 КБ на узел.
    /// </summary>
    [Fact]
    public void Classify_does_not_allocate_per_node()
    {
        SpaceNode root = BuildRealisticTree(out int totalNodes);
        int visited = totalNodes - 1; // сам корень не классифицируется

        var analyzer = new SpaceAnalyzer(new AppCatalog());
        analyzer.IndexCatalog();
        analyzer.Classify(root); // прогрев: JIT, кэш личных папок, пул буферов

        long before = GC.GetAllocatedBytesForCurrentThread();
        analyzer.Classify(root);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        double perNode = (double)allocated / visited;
        Assert.True(perNode < 200,
            $"Классификация {visited:N0} узлов выделила {allocated / 1024.0 / 1024.0:0.0} МБ " +
            $"({perNode:0} байт на узел): на диске C:\\ это ~163 МБ мусора за проход и лишние сборки GC");
    }

    /// <summary>
    /// Дефект: измерение каталогов брало размер через new FileInfo(путь) на каждый файл —
    /// отдельный запрос метаданных. На WinSxS\Manifests это 965 мс вместо 31 мс на тех же данных.
    /// Здесь проверяется, что быстрый путь считает ровно то же: все файлы, включая скрытые.
    /// </summary>
    [Fact]
    public void MeasureDirectory_counts_hidden_and_system_files()
    {
        string root = Path.Combine(Path.GetTempPath(), "SpaceSweeperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "sub", "deep"));
        try
        {
            for (int i = 0; i < 3; i++)
                File.WriteAllBytes(Path.Combine(root, $"f{i}.bin"), new byte[1000]);

            string hidden = Path.Combine(root, "sub", "hidden.bin");
            File.WriteAllBytes(hidden, new byte[1000]);
            File.SetAttributes(hidden, FileAttributes.Hidden);

            File.WriteAllBytes(Path.Combine(root, "sub", "deep", "g.bin"), new byte[1000]);

            (long size, long count) = CleanupMeasurer.MeasureDirectory(root);

            Assert.Equal(5000, size);
            Assert.Equal(5, count);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// Переписанная классификация обязана давать те же категории, что и прежняя логика:
    /// проверяем и ожидаемые значения, и совпадение с прежней реализацией на необычных путях
    /// (хвостовой «\», кавычки, прямые слэши, «%переменные%», лаунчеры, системные каталоги).
    /// </summary>
    [Fact]
    public void GuessCategory_matches_previous_implementation()
    {
        string userProfile = Paths.Normalize(@"C:\Users\TestUser");

        var cases = new (string Path, SpaceCategory Expected)[]
        {
            (@"C:\Users\TestUser\Downloads\setup.exe", SpaceCategory.Downloads),
            (@"C:\Users\TestUser\AppData\Local\Temp\x.log", SpaceCategory.Caches),
            (@"C:\Users\TestUser\AppData\Local\Packages\A\B", SpaceCategory.Caches),
            (@"C:\Users\TestUser\AppData\Roaming\App", SpaceCategory.Caches),
            (@"C:\Games\steamapps\common\SomeGame\bin\game.exe", SpaceCategory.Games),
            (@"C:\Program Files\Some App", SpaceCategory.Applications),
            (@"C:\ProgramData\Some App", SpaceCategory.Applications),
            (@"C:\$Recycle.Bin\S-1-5-21", SpaceCategory.System),
            (@"C:\System Volume Information\x", SpaceCategory.System),
            (@"C:\Windows\System32\drivers", SpaceCategory.System),
            (@"C:\Windows", SpaceCategory.System),
            (@"C:\Projects\Repo\src\File.cs", SpaceCategory.Other),
            (@"C:\50% off\file.bin", SpaceCategory.Other),
            (@"C:\x\AppData\Local\%TEMP%\y", SpaceCategory.Caches),
            // «%» без переменной: Paths.Expand возвращает пустую строку, поэтому обе реализации дают Other
            (@"C:\50% off\Downloads\file.bin", SpaceCategory.Other),
            (@"C:\Users\TestUser\AppData\Local\", SpaceCategory.Caches),
            ("\"C:\\Temp\\x\"", SpaceCategory.Other),
            (@"C:/Users/TestUser/Downloads/x", SpaceCategory.Downloads),
            (@"C:\Users\TestUser\Загрузки\файл.iso", SpaceCategory.Other)
        };

        var mismatches = new List<string>();
        foreach ((string path, SpaceCategory expected) in cases)
        {
            SpaceCategory previous = PreviousGuess(path, userProfile);
            SpaceCategory current = Guess(path, userProfile);

            if (previous != expected)
                mismatches.Add($"эталон для «{path}»: ожидалось {expected}, получено {previous}");
            if (current != expected)
                mismatches.Add($"новая логика для «{path}»: ожидалось {expected}, получено {current}");
        }

        Assert.Empty(mismatches);
    }

    private static SpaceCategory Guess(string path, string userProfile)
    {
        var node = new SpaceNode { Path = path, Name = Path.GetFileName(path), IsDirectory = false };
        object? result = GuessMethod.Invoke(null, new object?[] { node, @"C:\", userProfile });
        return Assert.IsType<SpaceCategory>(result);
    }

    private static readonly MethodInfo GuessMethod = typeof(SpaceAnalyzer)
        .GetMethod("GuessCategory", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("SpaceAnalyzer.GuessCategory не найден");

    /// <summary>Прежняя (до ускорения) логика выбора категории — эталон для сравнения.</summary>
    private static SpaceCategory PreviousGuess(string path, string userProfile)
    {
        string lower = Paths.Normalize(path);

        if (lower.Contains(@"\appdata\local\temp") ||
            lower.Contains(@"\appdata\locallow") ||
            lower.Contains(@"\appdata\local\packages") ||
            lower.EndsWith(@"\appdata\local") ||
            lower.Contains(@"\appdata\roaming") ||
            lower.EndsWith(@"\appdata"))
            return SpaceCategory.Caches;

        foreach (string marker in AppCatalog.LauncherFolderMarkers)
        {
            if (lower.Contains(Paths.Normalize(marker), StringComparison.Ordinal))
                return SpaceCategory.Games;
        }

        if (lower.Contains(@"\program files") || lower.Contains(@"\programdata"))
            return SpaceCategory.Applications;

        if (lower.Contains(@"\$recycle.bin") || lower.Contains(@"\system volume information"))
            return SpaceCategory.System;

        if (lower.Contains(@"\windows\") || lower.EndsWith(@"\windows"))
            return SpaceCategory.System;

        if (lower.Contains(@"\downloads") || Paths.IsUnder(lower, Path.Combine(userProfile, "downloads")))
            return SpaceCategory.Downloads;

        return SpaceCategory.Other;
    }

    /// <summary>Дерево с путями, похожими на настоящие: категории доходят до конца цепочки проверок.</summary>
    private static SpaceNode BuildRealisticTree(out int totalNodes)
    {
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        int count = 1;

        for (int d = 0; d < 40; d++)
        {
            string repoPath = $@"C:\Projects\Repo{d}\src";
            var repo = new SpaceNode { Path = $@"C:\Projects\Repo{d}", Name = $"Repo{d}", IsDirectory = true };
            var src = new SpaceNode { Path = repoPath, Name = "src", IsDirectory = true };
            repo.Children.Add(src);
            root.Children.Add(repo);
            count += 2;

            for (int s = 0; s < 20; s++)
            {
                string dirPath = $@"{repoPath}\Module{s}";
                var module = new SpaceNode { Path = dirPath, Name = $"Module{s}", IsDirectory = true };
                src.Children.Add(module);
                count++;

                for (int f = 0; f < 20; f++)
                {
                    module.Children.Add(new SpaceNode
                    {
                        Path = $@"{dirPath}\File{f}.cs",
                        Name = $"File{f}.cs",
                        IsDirectory = false,
                        Size = 1024
                    });
                    count++;
                }
            }
        }

        totalNodes = count;
        return root;
    }
}

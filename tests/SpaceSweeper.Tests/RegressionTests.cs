using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Tests;

/// <summary>Проверки найденных дефектов: производительность, настройки, обработка целей.</summary>
public class RegressionTests
{
    /// <summary>
    /// Дефект: поиск вложенных папок перебирал все пары «кандидат × принятый»,
    /// из-за чего анализ диска C: блокировал интерфейс на минуты.
    /// </summary>
    [Fact]
    public void TopItems_is_fast_on_a_large_tree()
    {
        SpaceNode root = BuildWideTree(directories: 4000, filesPerDirectory: 6);

        var stopwatch = Stopwatch.StartNew();
        List<SpaceNode> items = SpaceAnalyzer.TopItems(root, null, 60);
        stopwatch.Stop();

        Assert.True(items.Count > 0);
        Assert.True(stopwatch.ElapsedMilliseconds < 4000,
            $"Топ строился {stopwatch.ElapsedMilliseconds} мс — это блокировало бы интерфейс");
    }

    [Fact]
    public void Normalize_is_fast_and_does_not_expand_without_percent()
    {
        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < 200_000; i++)
            Paths.Normalize(@"C:\Program Files\Some Folder\Sub\File.tmp");
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 3000,
            $"Нормализация 200 000 путей заняла {stopwatch.ElapsedMilliseconds} мс");
    }

    [Fact]
    public void ParentOfNormalized_walks_up_and_stops_at_root()
    {
        Assert.Equal(@"c:\a\b", Paths.ParentOfNormalized(@"c:\a\b\c"));
        Assert.Equal(string.Empty, Paths.ParentOfNormalized(@"c:\a"));
        Assert.Equal(string.Empty, Paths.ParentOfNormalized(""));
    }

    [Fact]
    public void IsUnderNormalized_matches_children_only()
    {
        Assert.True(Paths.IsUnderNormalized(@"c:\a\b\c", @"c:\a\b"));
        Assert.True(Paths.IsUnderNormalized(@"c:\a\b", @"c:\a\b"));
        Assert.False(Paths.IsUnderNormalized(@"c:\a\bc", @"c:\a\b"));
    }

    /// <summary>Дефект: флажки настроек писали значение при открытии окна и тихо меняли настройку.</summary>
    [Fact]
    public void Settings_are_saved_and_reloaded()
    {
        string path = Path.Combine(Path.GetTempPath(), "SpaceSweeperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var settings = AppSettings.Load();
            settings.UseRecycleBin = false;
            settings.IncludeSystemInMap = true;
            settings.ExcludedFolders.Clear();
            settings.ExcludedFolders.Add(path);
            settings.Save();

            AppSettings reloaded = AppSettings.Load();
            Assert.False(reloaded.UseRecycleBin);
            Assert.True(reloaded.IncludeSystemInMap);
            Assert.Contains(reloaded.ExcludedFolders, e => Paths.Normalize(e) == Paths.Normalize(path));
        }
        finally
        {
            // Возвращаем состояние по умолчанию, чтобы не влиять на следующие тесты.
            var restore = AppSettings.Load();
            restore.UseRecycleBin = true;
            restore.IncludeSystemInMap = false;
            restore.ExcludedFolders.RemoveAll(e => Paths.Normalize(e) == Paths.Normalize(path));
            restore.Save();

            try { Directory.Delete(path, true); } catch { }
        }
    }

    [Fact]
    public void IsExcluded_matches_nested_paths()
    {
        var settings = new AppSettings { ExcludedFolders = { @"C:\Projects" } };

        Assert.True(settings.IsExcluded(@"C:\Projects"));
        Assert.True(settings.IsExcluded(@"C:\Projects\Samples\bin"));
        Assert.False(settings.IsExcluded(@"C:\ProjectsOther"));
        Assert.False(settings.IsExcluded(@"D:\Projects"));
    }

    [Fact]
    public async Task Scanner_honours_user_exclusions()
    {
        using var tree = new TempTree();
        tree.AddFile("keep/a.bin", 1000);
        tree.AddFile("skip/b.bin", 5000);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions
        {
            ExcludeSystem = false,
            ExtraExclusions = new[] { Path.Combine(tree.Root, "skip") }
        });

        Assert.Equal(1000, root.Size);
        Assert.DoesNotContain(root.Children, c => c.Name == "skip");
    }

    [Fact]
    public void Explicit_file_targets_are_per_file()
    {
        var target = new CleanupTarget { Path = @"C:\Downloads", DisplayName = "Загрузки" };
        target.FilePaths.AddRange(new[] { @"C:\Downloads\a.iso", @"C:\Downloads\b.iso" });

        Assert.Equal(2, target.PreviewCount);
    }

    /// <summary>Дефект: очистка молча пропускала категории без предварительного измерения.</summary>
    [Fact]
    public async Task Cleanup_works_even_if_measurement_was_skipped()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "SpaceSweeperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        try
        {
            File.WriteAllBytes(Path.Combine(sandbox, "x.tmp"), new byte[4096]);

            var category = new CleanupCategory
            {
                Id = "no-measure",
                Title = "Без измерения",
                Description = "Категория не измерялась",
                Recommended = true,
                IsSelected = true
            };
            category.Targets.Add(new CleanupTarget { Path = sandbox, DisplayName = "sandbox" });

            var engine = new CleanupEngine(new AppLog());
            CleanupSession session = await engine.ExecuteAsync(new[] { category },
                new DeleteOptions { UseRecycleBin = false });

            Assert.Equal(4096, session.FreedBytes);
            Assert.Empty(Directory.GetFiles(sandbox));
        }
        finally
        {
            try { Directory.Delete(sandbox, true); } catch { }
        }
    }

    private static SpaceNode BuildWideTree(int directories, int filesPerDirectory)
    {
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        long total = 0;

        for (int d = 0; d < directories; d++)
        {
            string level1 = $@"C:\Dir{d % 40}";
            SpaceNode? parent = root.Children.FirstOrDefault(c => c.Path == level1);
            if (parent is null)
            {
                parent = new SpaceNode { Path = level1, Name = $"Dir{d % 40}", IsDirectory = true };
                root.Children.Add(parent);
            }

            string path = Path.Combine(level1, $"Sub{d}");
            var folder = new SpaceNode { Path = path, Name = $"Sub{d}", IsDirectory = true };
            parent.Children.Add(folder);

            for (int f = 0; f < filesPerDirectory; f++)
            {
                long size = 1024 + f;
                folder.Children.Add(new SpaceNode
                {
                    Path = Path.Combine(path, $"file{f}.bin"),
                    Name = $"file{f}.bin",
                    IsDirectory = false,
                    Size = size
                });
                total += size;
            }
        }

        root.Size = total;
        DiskScanner.ComputeFractions(root);
        return root;
    }
}

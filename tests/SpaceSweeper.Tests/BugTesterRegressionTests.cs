using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.Tests;

/// <summary>
/// Независимая приёмка итерации 1 (волна 3, bug-tester, задача t9).
///
/// Тесты написаны проверяющим, а не автором исправления, и намеренно не повторяют
/// арифметику продукта: эталонный обход ниже — своя реализация на
/// <see cref="Directory.GetFiles(string)"/> / <see cref="Directory.GetDirectories(string)"/>
/// (продукт ходит через <c>Directory.EnumerateFileSystemEntries</c> с префиксом <c>\\?\</c>).
///
/// Что проверяется:
/// 1) P-01: <c>CleanupMeasurer.MeasureDirectory</c> считает байты и объекты ровно так же,
///    как независимый обход (скрытые файлы входят, junction не разворачивается).
/// 2) P-01: исправленная реализация заметно быстрее прежней схемы «new FileInfo на каждый
///    файл» на реальной папке с тысячами файлов (<c>SoftwareDistribution\Download</c>).
///    На коде до исправления тест падает: там ровно эта схема.
/// 3) D-04: сумма категорий равна объёму дерева, файлы в корне не теряются и не считаются
///    дважды, доли дают 100 %.
/// </summary>
public class BugTesterRegressionTests
{
    [Fact]
    public void MeasureDirectory_matches_independent_reference_walk_including_hidden_files_and_junction()
    {
        string root = NewTempDir("md");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sub", "deep"));
            WriteFile(Path.Combine(root, "normal.txt"), 1000);
            WriteFile(Path.Combine(root, "hidden.bin"), 1000, hidden: true);
            WriteFile(Path.Combine(root, "sub", "data.bin"), 1000);
            WriteFile(Path.Combine(root, "sub", "deep", "g.bin"), 1000);

            string outside = NewTempDir("outside");
            try
            {
                WriteFile(Path.Combine(outside, "outside.bin"), 2500);
                bool junction = TryCreateJunction(Path.Combine(root, "link"), outside);

                (long Size, long Count) expected = ReferenceWalk(root);
                (long Size, long Count) actual = CleanupMeasurer.MeasureDirectory(root);

                Assert.Equal(expected.Size, actual.Size);
                Assert.Equal(expected.Count, actual.Count);
                // Скрытый файл входит в объём, содержимое junction — нет.
                Assert.Equal(4000, actual.Size);
                Assert.Equal(4, actual.Count);
                if (junction)
                {
                    Assert.Equal(4, actual.Count);
                }
            }
            finally
            {
                TryDelete(outside);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void MeasureDirectory_is_much_faster_than_per_file_FileInfo_walk()
    {
        const string folder = @"C:\Windows\SoftwareDistribution\Download";
        if (!Directory.Exists(folder))
        {
            return; // папки нет (не-Windows-конфигурация) — сравнивать не с чем
        }

        (long Size, long Count) reference = ReferenceWalk(folder);
        Assert.True(reference.Count > 100, $"ожидалась папка с тысячами файлов, а не {reference.Count}");

        (long Size, long Count) product = CleanupMeasurer.MeasureDirectory(folder);
        Assert.Equal(reference.Size, product.Size);
        Assert.Equal(reference.Count, product.Count);

        double productMs = MinOf3(() => CleanupMeasurer.MeasureDirectory(folder));
        double legacyMs = MinOf3(() => ReferenceWalk(folder));

        // До P-01 здесь был обход «new FileInfo на каждый файл» — эталон ниже его и воспроизводит.
        // На исправленном коде отношение 0,1–0,2; порог 0,6 оставляет запас на шум.
        Assert.True(productMs < legacyMs * 0.6,
            $"MeasureDirectory {productMs:0} мс против прежней схемы {legacyMs:0} мс (ожидалось < 60 %)");
    }

    [Fact]
    public void SumByCategory_covers_root_files_and_shares_are_complete()
    {
        SpaceNode root = DirNode(@"C:\accept", "accept");
        SpaceNode games = DirNode(@"C:\accept\games", "games");
        Child(games, FileNode(@"C:\accept\games\a.bin", 11000));
        SpaceNode caches = DirNode(@"C:\accept\caches", "caches");
        Child(caches, FileNode(@"C:\accept\caches\b.tmp", 5000));
        SpaceNode docs = DirNode(@"C:\accept\docs", "docs");
        Child(docs, FileNode(@"C:\accept\docs\c.pdf", 2000));
        Child(root, games);
        Child(root, caches);
        Child(root, docs);
        Child(root, FileNode(@"C:\accept\root-archive.iso", 10000));

        // Классификацию здесь не проверяем: категории задаются явно, чтобы тест ловил
        // именно раскладку байтов по категориям (D-04), а не эвристики GuessCategory.
        SetCategory(games, SpaceCategory.Games);
        SetCategory(caches, SpaceCategory.Caches);
        SetCategory(docs, SpaceCategory.Documents);

        Dictionary<SpaceCategory, long> sums = SpaceAnalyzer.SumByCategory(root);
        long total = sums.Values.Sum();

        Assert.Equal(root.Size, total);
        Assert.Equal(10000, sums[SpaceCategory.Other]);
        Assert.Equal(11000, sums[SpaceCategory.Games]);
        Assert.Equal(5000, sums[SpaceCategory.Caches]);
        Assert.Equal(2000, sums[SpaceCategory.Documents]);

        DiskScanner.ComputeFractions(root);
        double shares = 0;
        foreach (SpaceNode child in root.Children)
        {
            shares += child.SizeFraction;
        }

        Assert.Equal(1.0, shares, 6);
    }

    // ------------------------------------------------------------------ безопасность удаления

    /// <summary>
    /// Независимая проверка безопасности удаления двумя сценариями:
    /// (1) файл из измеренного списка не обходит защиту системного пути (C-01);
    /// (2) при отказе корзины файл остаётся на месте и не удаляется безвозвратно (C-02).
    /// Авторские проверки этих же дефектов лежат в CoreFixTests — здесь они повторены
    /// другой рукой на других данных.
    /// </summary>
    [Fact]
    public async Task Measured_file_list_cannot_bypass_protection_and_recycle_failure_keeps_file()
    {
        string root = NewTempDir("safety");
        try
        {
            // (1) песочница, в пути которой есть «Windows\System32».
            string protectedLooking = Path.Combine(root, "Windows", "System32", "fake-protected.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(protectedLooking)!);
            WriteFile(protectedLooking, 1024);

            var engine = new CleanupEngine(new AppLog());
            CleanupSession protectedRun = await engine.ExecuteAsync(
                new[] { Single("large-files", "::largefiles", new[] { protectedLooking }) },
                new DeleteOptions { UseRecycleBin = false });
            CleanupResult protectedResult = Assert.Single(Assert.Single(protectedRun.Reports).Results);

            Assert.True(
                protectedResult.Outcome is CleanupOutcome.Protected or CleanupOutcome.Failed,
                $"защищённый путь не должен удаляться, получено {protectedResult.Outcome}");
            Assert.Equal(0, protectedResult.FreedBytes);
            Assert.True(File.Exists(protectedLooking), "файл защищённого пути остаётся на месте");

            // (2) отказ оболочки: путь с префиксом \\?\ переместить в корзину нельзя.
            string victim = Path.Combine(root, "recycle-victim.bin");
            WriteFile(victim, 2048);
            CleanupSession recycleRun = await engine.ExecuteAsync(
                new[] { Single("keeps-file", @"\\?\" + victim) },
                new DeleteOptions { UseRecycleBin = true });
            CleanupResult recycleResult = Assert.Single(Assert.Single(recycleRun.Reports).Results);

            Assert.Equal(CleanupOutcome.Failed, recycleResult.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(recycleResult.Error), "причина отказа видна в отчёте");
            Assert.Equal(0, recycleResult.MovedBytes);
            Assert.Equal(0, recycleRun.FreedBytes);
            Assert.True(File.Exists(victim), "при отказе корзины файл не исчезает безвозвратно");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static CleanupCategory Single(string id, string path, IEnumerable<string>? files = null)
    {
        var category = new CleanupCategory
        {
            Id = id,
            Title = id,
            Description = "независимая проверка",
            Recommended = true,
            IsSelected = true
        };

        var target = new CleanupTarget { Path = path, DisplayName = id };
        if (files is not null)
        {
            target.FilePaths = files.ToList();
        }

        category.Targets.Add(target);
        return category;
    }

    // ------------------------------------------------------------------ независимый обход

    /// <summary>Эталонный обход: скрытые/системные файлы входят, junction не разворачивается.</summary>
    private static (long Size, long Count) ReferenceWalk(string dir)
    {
        long size = 0;
        long count = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch (Exception)
            {
                files = Array.Empty<string>();
            }

            foreach (string file in files)
            {
                try
                {
                    size += new FileInfo(file).Length;
                    count++;
                }
                catch (Exception)
                {
                    // исчез между перечислением и чтением — как и продукт, пропускаем
                }
            }

            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(current);
            }
            catch (Exception)
            {
                subdirs = Array.Empty<string>();
            }

            foreach (string subdir in subdirs)
            {
                try
                {
                    if ((File.GetAttributes(subdir) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    stack.Push(subdir);
                }
                catch (Exception)
                {
                    // нет доступа — пропускаем ветку
                }
            }
        }

        return (size, count);
    }

    // ------------------------------------------------------------------ помощники

    private static double MinOf3(Func<(long Size, long Count)> action)
    {
        double min = double.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            if (sw.Elapsed.TotalMilliseconds < min)
            {
                min = sw.Elapsed.TotalMilliseconds;
            }
        }

        return min;
    }

    private static string NewTempDir(string prefix) =>
        Directory.CreateTempSubdirectory(prefix + "-").FullName;

    private static void WriteFile(string path, int bytes, bool hidden = false)
    {
        File.WriteAllBytes(path, new byte[bytes]);
        if (hidden)
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process process = Process.Start(psi)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            return Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            foreach (string link in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(link);
                }
            }
        }
        catch (Exception)
        {
            // лучший-effort: подчистка не должна скрывать результат теста
        }

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception)
        {
            // подчистка не должна скрывать результат теста
        }
    }

    private static SpaceNode DirNode(string path, string name) =>
        new() { Path = path, Name = name, IsDirectory = true };

    private static SpaceNode FileNode(string path, long size) =>
        new() { Path = path, Name = System.IO.Path.GetFileName(path), Size = size };

    private static void SetCategory(SpaceNode node, SpaceCategory category)
    {
        node.Category = category;
        foreach (SpaceNode child in node.Children)
        {
            SetCategory(child, category);
        }
    }

    private static SpaceNode Child(SpaceNode parent, SpaceNode child)
    {
        parent.Children.Add(child);
        if (child.IsDirectory)
        {
            parent.Size += child.Size;
            parent.FolderCount += 1 + child.FolderCount;
            parent.FileCount += child.FileCount;
        }
        else
        {
            parent.Size += child.Size;
            parent.FileCount += 1;
        }

        return child;
    }
}
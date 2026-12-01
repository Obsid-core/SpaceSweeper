using System.Diagnostics;
using System.Text.Json;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Verify;

/// <summary>
/// Независимая проверка движка сканирования и правил очистки.
/// Очистка здесь никогда не выполняется: только измерение.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("Использование:");
            Console.WriteLine("  SpaceSweeper.Verify scan <путь> [--exclude-system true|false] [--deep]");
            Console.WriteLine("  SpaceSweeper.Verify cleanup [recommended|advanced|all]");
            Console.WriteLine("  SpaceSweeper.Verify inventory");
            return 2;
        }

        return args[0].ToLowerInvariant() switch
        {
            "scan" => await ScanAsync(args.Skip(1).ToArray()),
            "cleanup" => await CleanupAsync(args.Skip(1).ToArray()),
            "inventory" => await InventoryAsync(),
            "deletion" => SpaceSweeper.Core.Tests.DeletionProbe.Run(),
            "bench" => await Benchmark.RunAsync(args.Length > 1 ? Path.GetFullPath(args[1]) : @"C:\"),
            _ => Unknown(args[0])
        };
    }

    private static int Unknown(string command)
    {
        Console.WriteLine($"Неизвестная команда: {command}");
        return 2;
    }

    private static async Task<int> ScanAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("Укажите путь для сканирования.");
            return 2;
        }

        string root = Path.GetFullPath(args[0]);
        bool excludeSystem = true;
        bool deep = args.Contains("--deep", StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--exclude-system", StringComparison.OrdinalIgnoreCase))
                excludeSystem = args[i + 1].Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        if (!Directory.Exists(root))
        {
            Console.WriteLine($"Путь не найден: {root}");
            return 2;
        }

        var scanner = new DiskScanner();
        var stopwatch = Stopwatch.StartNew();
        SpaceNode tree = await scanner.ScanAsync(root, new ScanOptions { ExcludeSystem = excludeSystem });
        stopwatch.Stop();

        var control = Stopwatch.StartNew();
        (long controlBytes, long controlFiles, long controlDirs) = CountDirect(root, excludeSystem);
        control.Stop();

        var result = new
        {
            root,
            excludeSystem,
            scanner = new
            {
                bytes = tree.Size,
                files = tree.FileCount,
                folders = tree.FolderCount,
                seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 2)
            },
            control = new
            {
                bytes = controlBytes,
                files = controlFiles,
                folders = controlDirs,
                seconds = Math.Round(control.Elapsed.TotalSeconds, 2)
            },
            match = tree.Size == controlBytes && tree.FileCount == controlFiles
        };

        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));

        if (deep)
        {
            Console.WriteLine();
            Console.WriteLine("Крупнейшие папки первого уровня:");
            foreach (SpaceNode child in tree.Children.OrderByDescending(c => c.Size).Take(15))
                Console.WriteLine($"  {Format.Bytes(child.Size),12}  {child.Name}");
        }

        return result.match ? 0 : 1;
    }

    /// <summary>Измеряет категории очистки. Ничего не удаляет.</summary>
    private static async Task<int> CleanupAsync(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
        var categories = new List<CleanupCategory>();

        if (mode is "recommended" or "all") categories.AddRange(CleanupRules.BuildRecommended());
        if (mode is "advanced" or "all") categories.AddRange(CleanupRules.BuildAdvanced());

        var measurer = new CleanupMeasurer();
        var stopwatch = Stopwatch.StartNew();
        await measurer.MeasureAllAsync(categories);
        stopwatch.Stop();

        long totalRecommended = 0;
        long totalAdvanced = 0;

        foreach (CleanupCategory category in categories)
        {
            string group = category.Recommended ? "РЕКОМЕНДУЕМАЯ" : "ДОПОЛНИТЕЛЬНАЯ";
            Console.WriteLine();
            Console.WriteLine($"[{group}] {category.Title} — {Format.Bytes(category.TotalSize)}, " +
                              $"объектов {Format.Count(category.TotalItems)}, риск: {category.RiskText}");

            foreach (CleanupTarget target in category.Targets.OrderByDescending(t => t.Size))
            {
                string state = target.Exists ? "" : "  (не найдено)";
                Console.WriteLine($"    {Format.Bytes(target.Size),12}  {Format.Count(target.ItemCount),8}  {target.Path}{state}");
            }

            if (category.Recommended) totalRecommended += category.TotalSize;
            else totalAdvanced += category.TotalSize;
        }

        Console.WriteLine();
        Console.WriteLine($"ИТОГО рекомендуемая очистка: {Format.Bytes(totalRecommended)}");
        Console.WriteLine($"ИТОГО дополнительная очистка: {Format.Bytes(totalAdvanced)}");
        Console.WriteLine($"Измерение заняло: {stopwatch.Elapsed.TotalSeconds:0.0} с");

        return 0;
    }

    /// <summary>Показывает найденные игры и программы.</summary>
    private static async Task<int> InventoryAsync()
    {
        var catalog = new AppCatalog();
        var stopwatch = Stopwatch.StartNew();
        await catalog.BuildAsync();
        stopwatch.Stop();

        Console.WriteLine($"Игр найдено: {catalog.Games.Count}, программ: {catalog.Applications.Count} " +
                          $"(за {stopwatch.Elapsed.TotalSeconds:0.0} с)");

        Console.WriteLine();
        Console.WriteLine("Игры:");
        foreach (InstalledGame game in catalog.Games.OrderBy(g => g.Launcher).ThenBy(g => g.Name))
            Console.WriteLine($"  [{game.Launcher}] {game.Name}\n      {game.InstallPath}");

        Console.WriteLine();
        Console.WriteLine("Программы (первые 25 по заявленному размеру):");
        foreach (InstalledApplication app in catalog.Applications.Take(25))
            Console.WriteLine($"  {Format.Bytes(app.EstimatedSizeBytes),12}  {app.Name} — {app.InstallLocation}");

        return 0;
    }

    /// <summary>Контрольный обход на основе стека, независимый от DiskScanner.</summary>
    private static (long Bytes, long Files, long Dirs) CountDirect(string root, bool excludeSystem)
    {
        long bytes = 0;
        long files = 0;
        long dirs = 0;
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(Paths.ToLong(current)).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = 0
                });
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                try
                {
                    if (SystemPaths.BlockedNames.Contains(entry.Name)) continue;

                    FileAttributes attrs = entry.Attributes;
                    if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;

                    if (attrs.HasFlag(FileAttributes.Directory))
                    {
                        if (excludeSystem && SystemPaths.IsProtected(entry.FullName)) continue;
                        dirs++;
                        stack.Push(entry.FullName);
                    }
                    else
                    {
                        bytes += entry is FileInfo fi ? fi.Length : 0;
                        files++;
                    }
                }
                catch { }
            }
        }

        return (bytes, files, dirs);
    }
}

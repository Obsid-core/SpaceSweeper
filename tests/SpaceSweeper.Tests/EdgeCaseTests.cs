using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;
using SpaceSweeper.App.ViewModels;

namespace SpaceSweeper.Tests;

/// <summary>Граничные случаи: пустые папки, недоступные пути, отмена, большие числа.</summary>
public class EdgeCaseTests
{
    [Fact]
    public async Task Scan_of_empty_directory_returns_zero()
    {
        using var tree = new TempTree();

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        Assert.Equal(0, root.Size);
        Assert.Equal(0, root.FileCount);
        Assert.Empty(root.Children);
    }

    [Fact]
    public async Task Scan_of_single_file_directory_counts_it()
    {
        using var tree = new TempTree();
        tree.AddFile("only.bin", 777);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        Assert.Equal(777, root.Size);
        Assert.Equal(1, root.FileCount);
    }

    [Fact]
    public async Task Scan_skips_reparse_points_without_failing()
    {
        using var tree = new TempTree();
        tree.AddFile("real/data.bin", 1000);

        string link = Path.Combine(tree.Root, "link");
        bool created = false;
        try
        {
            Directory.CreateSymbolicLink(link, tree.Root);
            created = true;
        }
        catch
        {
            // Создание ссылок может быть запрещено политикой — тест всё равно валиден.
        }

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        // Даже если ссылка создана, она не должна разворачиваться и удваивать размер.
        Assert.Equal(1000, root.Size);
        if (created) Assert.DoesNotContain(root.Children, c => c.Name == "link");
    }

    [Fact]
    public async Task Fractions_handle_empty_tree_without_division_by_zero()
    {
        using var tree = new TempTree();

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        Assert.Equal(0, root.SizeFraction);
    }

    [Fact]
    public void SumByCategory_on_empty_root_returns_empty()
    {
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        Dictionary<SpaceCategory, long> totals = SpaceAnalyzer.SumByCategory(root);
        Assert.Empty(totals);
    }

    [Fact]
    public void TopItems_on_empty_root_returns_empty()
    {
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        Assert.Empty(SpaceAnalyzer.TopItems(root, null, 10));
    }

    [Fact]
    public void Format_handles_large_and_negative_values()
    {
        Assert.Equal("0 Б", Format.Bytes(-5));
        Assert.Equal("0 Б", Format.Bytes(0));
        Assert.Contains("ТБ", Format.Bytes(2L * 1024 * 1024 * 1024 * 1024));
    }

    [Fact]
    public void MeasureDirectory_can_be_cancelled()
    {
        using var tree = new TempTree();
        for (int i = 0; i < 30; i++) tree.AddFile($"f{i}/x{i}.bin", 512);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        (long size, long count) = CleanupMeasurer.MeasureDirectory(Path.Combine(tree.Root, "f0"), cts.Token);
        Assert.Equal(0, count);
        Assert.Equal(0, size);
    }

    [Fact]
    public async Task Scanner_respects_cancellation_mid_scan()
    {
        using var tree = new TempTree();
        for (int i = 0; i < 200; i++) tree.AddFile($"d{i}/f{i}.bin", 64);

        using var cts = new CancellationTokenSource();
        var scanner = new DiskScanner();

        // Отменяем почти сразу после старта: задача должна завершиться без исключения.
        var task = scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false }, cts.Token);
        cts.Cancel();
        SpaceNode root = await task;

        Assert.NotNull(root);
    }

    [Fact]
    public async Task Cancelled_cleanup_measurement_keeps_previous_results_and_can_be_retried()
    {
        using var tree = new TempTree();
        tree.AddFile("cache.bin", 512);
        var viewModel = new CleanupViewModel(recommended: true, new AppLog());
        var category = new CleanupCategory { Id = "test", Title = "Test", Description = "", Recommended = true };
        var target = new CleanupTarget { Path = tree.Root, DisplayName = "Cache", Size = 128, ItemCount = 1 };
        category.Targets.Add(target);
        viewModel.Categories.Clear();
        viewModel.Categories.Add(new CategoryViewModel(category, viewModel));

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelOnStart = true;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CleanupViewModel.IsMeasuring) && viewModel.IsMeasuring && cancelOnStart)
                viewModel.CancelCommand.Execute(null);
        };
        viewModel.MeasureCommand.CanExecuteChanged += (_, _) =>
        {
            if (viewModel.MeasureCommand.CanExecute(null)) completed.TrySetResult();
        };

        viewModel.MeasureCommand.Execute(null);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Анализ отменён", viewModel.StatusText);
        Assert.Equal(128, target.Size);
        Assert.False(viewModel.MeasurementCache.Contains(tree.Root));

        completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cancelOnStart = false;
        viewModel.MeasureCommand.Execute(null);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(512, target.Size);
        Assert.True(viewModel.MeasurementCache.Contains(tree.Root));
    }

    [Fact]
    public void CleanupCategory_totals_sum_targets()
    {
        var category = new CleanupCategory
        {
            Id = "x", Title = "X", Description = "d", Recommended = true
        };
        category.Targets.Add(new CleanupTarget { Path = @"C:\a", DisplayName = "a", Size = 100, ItemCount = 2 });
        category.Targets.Add(new CleanupTarget { Path = @"C:\b", DisplayName = "b", Size = 250, ItemCount = 3 });

        Assert.Equal(350, category.TotalSize);
        Assert.Equal(5, category.TotalItems);
        Assert.True(category.HasContent);
    }

    [Fact]
    public void CleanupSession_aggregates_reports()
    {
        var session = new CleanupSession();
        var report = new CleanupReport { CategoryId = "a", CategoryTitle = "A" };
        report.Results.Add(new CleanupResult
        {
            Path = "p", Outcome = CleanupOutcome.Deleted, FreedBytes = 100, DeletedCount = 2
        });
        session.Reports.Add(report);

        Assert.Equal(100, session.FreedBytes);
        Assert.Equal(2, session.DeletedCount);
        Assert.Equal(0, session.FailedCount);
    }

    [Fact]
    public void Blocked_paths_cover_windows_and_program_files()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.True(CleanupEngine.IsBlockedPath(Path.Combine(windir, "System32")));
        Assert.True(CleanupEngine.IsBlockedPath(Path.Combine(programFiles, "WindowsApps")));
        Assert.True(CleanupEngine.IsBlockedPath(@"C:\"));
        Assert.False(CleanupEngine.IsBlockedPath(Path.GetTempPath()));
    }
}

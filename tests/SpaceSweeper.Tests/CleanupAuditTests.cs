using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.Tests;

public class CleanupAuditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Directory_cleanup_preserves_nested_exclusions(bool useRecycleBin)
    {
        using var tree = new TempTree();
        string excluded = tree.AddFile(@"cache\group\keep\private.bin", 1024);
        string sibling = tree.AddFile(@"cache\group\keep-sibling\cache.bin", 256);
        string local = tree.AddFile(@"cache\group\clear.bin", 512);
        string cache = Path.Combine(tree.Root, "cache");
        var settings = new AppSettings { ExcludedFolders = [Path.GetDirectoryName(excluded)!] };
        CleanupCategory category = Category(new CleanupTarget { Path = cache, DisplayName = "Cache" });

        await new CleanupMeasurer(settings).MeasureAllAsync([category]);
        Assert.Equal(768, category.TotalSize);

        var engine = new CleanupEngine(new AppLog(), settings);
        CleanupSession session = await engine.ExecuteAsync([category], new DeleteOptions { UseRecycleBin = useRecycleBin });

        Assert.True(File.Exists(excluded));
        Assert.False(File.Exists(sibling));
        Assert.False(File.Exists(local));
        Assert.Equal(768, useRecycleBin ? session.MovedBytes : session.FreedBytes);
    }

    [Fact]
    public async Task Explicit_cleanup_honors_exclusions_even_with_extended_paths()
    {
        using var tree = new TempTree();
        string excluded = tree.AddFile(@"keep\private.bin", 1024);
        string allowed = tree.AddFile("allowed.bin", 512);
        var settings = new AppSettings { ExcludedFolders = [Path.GetDirectoryName(excluded)!] };
        CleanupCategory category = Category(new CleanupTarget
        {
            Path = "::largefiles",
            DisplayName = "Files",
            FilePaths = [@"\\?\" + excluded, allowed]
        });

        var engine = new CleanupEngine(new AppLog(), settings);
        CleanupSession session = await engine.ExecuteAsync([category], new DeleteOptions { UseRecycleBin = false });

        Assert.True(File.Exists(excluded));
        Assert.False(File.Exists(allowed));
        Assert.Equal(512, session.FreedBytes);
    }

    [Fact]
    public async Task Paging_and_hibernation_files_are_filtered_at_measurement_and_deletion()
    {
        using var tree = new TempTree();
        string[] systemFiles = ["PaGeFiLe.Sys", "hiberfil.sys", "swapfile.sys"];
        string[] systemPaths = systemFiles.Select(name => tree.AddFile(name, 2048)).ToArray();
        string allowed = tree.AddFile("archive.bin", 1024);
        var target = new CleanupTarget { Path = "::largefiles", DisplayName = "Files" };

        new CleanupMeasurer().MeasureLargeFiles(target, [tree.Root], [], minimumSize: 1);

        Assert.Equal([allowed], target.FilePaths);
        Assert.Equal(1024, target.Size);
        target.FilePaths.AddRange(systemPaths);
        await new CleanupEngine(new AppLog()).ExecuteAsync(
            [Category(target)], new DeleteOptions { UseRecycleBin = false });

        Assert.All(systemPaths, path => Assert.True(File.Exists(path)));
        Assert.False(File.Exists(allowed));
    }

    [Fact]
    public void Recycle_bin_setting_is_shared_by_both_cleanup_tabs_and_settings()
    {
        var settings = new AppSettings { UseRecycleBin = false };
        var log = new AppLog();
        var recommended = new CleanupViewModel(true, log, settings);
        var advanced = new CleanupViewModel(false, log, settings);
        var settingsPage = new SettingsViewModel(settings, log);
        var changed = new List<string>();
        recommended.PropertyChanged += (_, e) => changed.Add($"recommended.{e.PropertyName}");
        advanced.PropertyChanged += (_, e) => changed.Add($"advanced.{e.PropertyName}");
        settingsPage.PropertyChanged += (_, e) => changed.Add($"settings.{e.PropertyName}");

        Assert.False(recommended.UseRecycleBin);
        Assert.False(advanced.UseRecycleBin);
        Assert.False(settingsPage.UseRecycleBin);

        settings.UseRecycleBin = true;

        Assert.True(recommended.UseRecycleBin);
        Assert.True(advanced.UseRecycleBin);
        Assert.True(settingsPage.UseRecycleBin);
        Assert.Equal(["recommended.UseRecycleBin", "advanced.UseRecycleBin", "settings.UseRecycleBin"], changed);
    }

    [Fact]
    public async Task System_process_wait_can_be_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        Task<string?> process = CleanupEngine.RunSystemToolAsync("ping.exe", "-n 60 127.0.0.1", cancellation.Token);
        Assert.False(process.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => process.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task File_after_twenty_fifth_row_can_be_excluded_from_all_selected_cleanup_targets()
    {
        using var tree = new TempTree();
        string dir = tree.AddEmptyDirectory("files");
        string[] paths = Enumerable.Range(1, 26).Select(number => tree.AddFile($@"files\{number}.bin", number)).ToArray();
        var target = new CleanupTarget
        {
            Path = "::largefiles", DisplayName = "Files", Exists = true,
            FilePaths = paths.ToList(),
            FileSizes = paths.ToDictionary(path => path, path => new FileInfo(path).Length),
            Size = paths.Sum(path => new FileInfo(path).Length),
            ItemCount = paths.Length
        };
        var page = new CleanupViewModel(false, new AppLog());
        page.Categories.Clear();
        var previewCategory = new CategoryViewModel(Category(target), page);
        page.Categories.Add(previewCategory);
        previewCategory.Refresh();

        TargetViewModel preview = Assert.Single(previewCategory.Targets);
        Assert.Equal(26, preview.Preview.Count);
        CleanupPreviewFile last = preview.Preview[25];
        last.IsSelected = false;
        Assert.Equal(target.Size - 26, previewCategory.SelectedSize);
        Assert.DoesNotContain(last.Path, Assert.Single(previewCategory.SelectedTargets()).FilePaths);

        var plan = Category(Assert.Single(previewCategory.SelectedTargets()));
        var overlappingCategory = Category(new CleanupTarget { Path = dir, DisplayName = "Folder" });
        await new CleanupEngine(new AppLog()).ExecuteAsync(
            [plan, overlappingCategory], new DeleteOptions { UseRecycleBin = false, KeepFiles = [last.Path] });

        Assert.True(File.Exists(last.Path));
        Assert.All(paths[..^1], path => Assert.False(File.Exists(path)));
    }

    private static CleanupCategory Category(CleanupTarget target)
    {
        var category = new CleanupCategory
        {
            Id = target.Path, Title = target.DisplayName, Description = "", Recommended = false, IsSelected = true
        };
        category.Targets.Add(target);
        return category;
    }
}

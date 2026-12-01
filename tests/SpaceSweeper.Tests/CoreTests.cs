using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Tests;

/// <summary>Создаёт временное дерево файлов известного размера для проверок.</summary>
public sealed class TempTree : IDisposable
{
    public string Root { get; }

    public TempTree()
    {
        Root = Path.Combine(Path.GetTempPath(), "SpaceSweeperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public long ExpectedTotalBytes { get; private set; }
    public long ExpectedFileCount { get; private set; }

    public string AddFile(string relativePath, int sizeBytes)
    {
        string full = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var data = new byte[sizeBytes];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(full, data);

        ExpectedTotalBytes += sizeBytes;
        ExpectedFileCount++;
        return full;
    }

    public string AddEmptyDirectory(string relativePath)
    {
        string full = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); }
        catch { }
    }
}

public class DiskScannerTests
{
    [Fact]
    public async Task Scan_sums_exactly_the_bytes_on_disk()
    {
        using var tree = new TempTree();
        tree.AddFile("a.bin", 1024);
        tree.AddFile("sub/b.bin", 2048);
        tree.AddFile("sub/deep/c.bin", 4096);
        tree.AddFile("other/d.bin", 512);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        Assert.Equal(tree.ExpectedTotalBytes, root.Size);
        Assert.Equal(tree.ExpectedFileCount, root.FileCount);
    }

    [Fact]
    public async Task Scan_reports_folder_sizes_from_children()
    {
        using var tree = new TempTree();
        tree.AddFile("alpha/one.bin", 1000);
        tree.AddFile("alpha/two.bin", 2000);
        tree.AddFile("beta/three.bin", 500);

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        SpaceNode alpha = root.Children.Single(c => c.Name == "alpha");
        SpaceNode beta = root.Children.Single(c => c.Name == "beta");

        Assert.Equal(3000, alpha.Size);
        Assert.Equal(500, beta.Size);
        Assert.Equal(3500, root.Size);
    }

    [Fact]
    public async Task Scan_marks_files_and_directories_correctly()
    {
        using var tree = new TempTree();
        tree.AddFile("dir/file.bin", 128);
        tree.AddEmptyDirectory("empty");

        var scanner = new DiskScanner();
        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });

        SpaceNode dir = root.Children.Single(c => c.Name == "dir");
        SpaceNode empty = root.Children.Single(c => c.Name == "empty");
        SpaceNode file = dir.Children.Single();

        Assert.True(dir.IsDirectory);
        Assert.True(empty.IsDirectory);
        Assert.False(file.IsDirectory);
        Assert.Equal(0, empty.Size);
    }

    [Fact]
    public async Task Scan_can_be_cancelled_without_throwing()
    {
        using var tree = new TempTree();
        for (int i = 0; i < 40; i++) tree.AddFile($"n{i}/file{i}.bin", 256);

        var scanner = new DiskScanner();
        scanner.Cancel();

        SpaceNode root = await scanner.ScanAsync(tree.Root, new ScanOptions { ExcludeSystem = false });
        Assert.NotNull(root);
    }

    [Fact]
    public void ComputeFractions_gives_one_for_total()
    {
        var root = new SpaceNode { Path = @"C:\x", Name = "x", IsDirectory = true };
        var a = new SpaceNode { Path = @"C:\x\a", Name = "a", IsDirectory = true, Size = 750 };
        var b = new SpaceNode { Path = @"C:\x\b", Name = "b", IsDirectory = true, Size = 250 };
        root.Children.Add(a);
        root.Children.Add(b);

        DiskScanner.ComputeFractions(root);

        Assert.Equal(1000, root.Size);
        Assert.Equal(0.75, a.SizeFraction, 3);
        Assert.Equal(0.25, b.SizeFraction, 3);
    }
}

public class CleanupMeasurerTests
{
    [Fact]
    public void MeasureDirectory_counts_all_nested_bytes()
    {
        using var tree = new TempTree();
        tree.AddFile("x/a.bin", 300);
        tree.AddFile("x/y/b.bin", 700);

        (long size, long count) = CleanupMeasurer.MeasureDirectory(Path.Combine(tree.Root, "x"));

        Assert.Equal(1000, size);
        Assert.Equal(2, count);
    }

    [Fact]
    public void MeasureDirectory_on_missing_path_returns_zero()
    {
        (long size, long count) = CleanupMeasurer.MeasureDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Equal(0, size);
        Assert.Equal(0, count);
    }
}

public class PathsTests
{
    [Fact]
    public void Expand_resolves_environment_variables()
    {
        string expanded = Paths.Expand("%TEMP%");
        Assert.DoesNotContain('%', expanded);
        Assert.True(expanded.Length > 3);
    }

    [Fact]
    public void Expand_returns_empty_for_unknown_variable()
    {
        Assert.Equal(string.Empty, Paths.Expand("%SPACESWEEPER_NO_SUCH_VAR%\\sub"));
    }

    [Fact]
    public void IsUnder_matches_children_and_self()
    {
        Assert.True(Paths.IsUnder(@"C:\a\b\c", @"C:\a\b"));
        Assert.True(Paths.IsUnder(@"C:\a\b", @"C:\a\b"));
        Assert.False(Paths.IsUnder(@"C:\a\bc", @"C:\a\b"));
    }

    [Fact]
    public void LeafName_returns_last_segment()
    {
        Assert.Equal("Windows", Paths.LeafName(@"C:\Windows\"));
        Assert.Equal("file.txt", Paths.LeafName(@"C:\dir\file.txt"));
    }

    [Fact]
    public void ToLong_prefixes_only_long_paths()
    {
        Assert.Equal(@"C:\short", Paths.ToLong(@"C:\short"));
        string longPath = @"C:\" + new string('a', 300);
        Assert.StartsWith(@"\\?\", Paths.ToLong(longPath));
    }
}

public class SystemPathsTests
{
    [Fact]
    public void Windows_directory_is_protected()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(SystemPaths.IsProtected(windir));
        Assert.True(SystemPaths.IsProtected(Path.Combine(windir, "System32")));
    }

    [Fact]
    public void User_documents_are_not_protected()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        Assert.False(SystemPaths.IsProtected(docs));
    }

    [Fact]
    public void Temp_inside_windows_is_a_cleanable_cache()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(SystemPaths.IsProtected(Path.Combine(windir, "Temp")));
        Assert.True(SystemPaths.IsCleanableCache(Path.Combine(windir, "Temp")));
    }

    [Fact]
    public void System32_is_protected_and_not_cleanable()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system32 = Path.Combine(windir, "System32");
        Assert.True(SystemPaths.IsProtected(system32));
        Assert.False(SystemPaths.IsCleanableCache(system32));
    }

    [Fact]
    public void Nested_windows_logs_are_cleanable()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string cbsLogs = Path.Combine(windir, "Logs", "CBS");
        Assert.True(SystemPaths.IsProtected(cbsLogs));
        Assert.True(SystemPaths.IsCleanableCache(cbsLogs));
    }

    [Fact]
    public void SoftwareDistribution_download_is_cleanable()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string download = Path.Combine(windir, "SoftwareDistribution", "Download");
        Assert.True(SystemPaths.IsProtected(download));
        Assert.True(SystemPaths.IsCleanableCache(download));
    }
}

public class CleanupEngineSafetyTests
{
    [Fact]
    public void System32_is_blocked()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(CleanupEngine.IsBlockedPath(Path.Combine(windir, "System32")));
    }

    [Fact]
    public void Windows_logs_are_allowed()
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.False(CleanupEngine.IsBlockedPath(Path.Combine(windir, "Logs", "CBS")));
    }

    [Fact]
    public void User_temp_is_allowed()
    {
        Assert.False(CleanupEngine.IsBlockedPath(Path.GetTempPath()));
    }

    [Fact]
    public void User_profile_root_is_blocked()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(CleanupEngine.IsBlockedPath(profile));
    }

    [Fact]
    public void Drive_root_is_blocked()
    {
        Assert.True(CleanupEngine.IsBlockedPath(@"C:\"));
    }

    [Fact]
    public void Empty_path_is_blocked()
    {
        Assert.True(CleanupEngine.IsBlockedPath(string.Empty));
    }

    [Fact]
    public void Downloads_folder_is_allowed()
    {
        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Assert.False(CleanupEngine.IsBlockedPath(downloads));
    }

    [Fact]
    public void WindowsApps_is_blocked()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(CleanupEngine.IsBlockedPath(Path.Combine(programFiles, "WindowsApps", "SomePackage")));
    }
}

public class SpaceAnalyzerTests
{
    private static SpaceNode Dir(string path, long size, SpaceCategory category, SpaceNode? parent = null)
    {
        var node = new SpaceNode { Path = path, Name = Path.GetFileName(path.TrimEnd('\\')), IsDirectory = true, Category = category };
        if (parent is null) node.Size = size;
        else
        {
            node.Size = size;
            parent.Children.Add(node);
        }

        return node;
    }

    private static SpaceNode File(string path, long size, SpaceNode parent)
    {
        var node = new SpaceNode { Path = path, Name = Path.GetFileName(path), IsDirectory = false, Size = size };
        parent.Children.Add(node);
        return node;
    }

    [Fact]
    public void SumByCategory_partitions_the_disk_exactly()
    {
        //  C:\ (Other)
        //    Program Files (x86)  [Programs]  1000
        //      Steam              [Programs]   900
        //        steamapps        [Games]      800
        //          game.exe                     800
        //      other.dll                        100
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        SpaceNode pf = Dir(@"C:\Program Files (x86)", 1000, SpaceCategory.Applications, root);
        SpaceNode steam = Dir(@"C:\Program Files (x86)\Steam", 900, SpaceCategory.Applications, pf);
        SpaceNode steamapps = Dir(@"C:\Program Files (x86)\Steam\steamapps", 800, SpaceCategory.Games, steam);
        File(@"C:\Program Files (x86)\Steam\steamapps\game.exe", 800, steamapps);
        File(@"C:\Program Files (x86)\other.dll", 100, pf);
        root.Size = 1000;

        Dictionary<SpaceCategory, long> totals = SpaceAnalyzer.SumByCategory(root);

        Assert.Equal(1000, totals.Values.Sum());
        Assert.Equal(200, totals[SpaceCategory.Applications]);
        Assert.Equal(800, totals[SpaceCategory.Games]);
    }

    [Fact]
    public void SumByCategory_never_exceeds_total()
    {
        var root = new SpaceNode { Path = @"C:\", Name = "C:", IsDirectory = true, Category = SpaceCategory.Other };
        SpaceNode a = Dir(@"C:\a", 500, SpaceCategory.Games, root);
        Dir(@"C:\a\b", 500, SpaceCategory.Games, a);
        File(@"C:\a\b\f.bin", 500, a.Children[0]);
        root.Size = 500;

        Dictionary<SpaceCategory, long> totals = SpaceAnalyzer.SumByCategory(root);
        Assert.Equal(root.Size, totals.Values.Sum());
    }

    [Fact]
    public void RemoveNestedDuplicates_drops_child_that_repeats_parent()
    {
        var parent = new SpaceNode { Path = @"C:\Games", Name = "Games", IsDirectory = true, Size = 1000 };
        var child = new SpaceNode { Path = @"C:\Games\Sub", Name = "Sub", IsDirectory = true, Size = 990 };
        var other = new SpaceNode { Path = @"C:\Other", Name = "Other", IsDirectory = true, Size = 400 };

        List<SpaceNode> result = SpaceAnalyzer.RemoveNestedDuplicates(new[] { parent, child, other });

        Assert.Equal(2, result.Count);
        Assert.Contains(parent, result);
        Assert.Contains(other, result);
        Assert.DoesNotContain(child, result);
    }

    [Fact]
    public void RemoveNestedDuplicates_prefers_named_game_over_launcher_folder()
    {
        var launcher = new SpaceNode { Path = @"C:\Riot Games", Name = "Riot Games", IsDirectory = true, Size = 1000 };
        var game = new SpaceNode
        {
            Path = @"C:\Riot Games\VALORANT", Name = "VALORANT", IsDirectory = true,
            Size = 980, ProductName = "VALORANT"
        };

        List<SpaceNode> result = SpaceAnalyzer.RemoveNestedDuplicates(new[] { launcher, game });

        Assert.Single(result);
        Assert.Equal("VALORANT", result[0].ProductName);
    }

    [Fact]
    public void RemoveNestedDuplicates_keeps_small_child()
    {
        var parent = new SpaceNode { Path = @"C:\A", Name = "A", IsDirectory = true, Size = 1000 };
        var child = new SpaceNode { Path = @"C:\A\B", Name = "B", IsDirectory = true, Size = 200 };

        List<SpaceNode> result = SpaceAnalyzer.RemoveNestedDuplicates(new[] { parent, child });
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void RemoveNestedDuplicates_collapses_real_nvidia_chain()
    {
        const long gb = 1024L * 1024 * 1024;
        var programData = new SpaceNode { Path = @"C:\ProgramData", Name = "ProgramData", IsDirectory = true, Size = (long)(5.15 * gb) };
        var nvidia = new SpaceNode { Path = @"C:\ProgramData\NVIDIA Corporation", Name = "NVIDIA Corporation", IsDirectory = true, Size = (long)(3.95 * gb) };
        var nvidiaApp = new SpaceNode { Path = @"C:\ProgramData\NVIDIA Corporation\NVIDIA App", Name = "NVIDIA App", IsDirectory = true, Size = (long)(3.94 * gb) };
        var update = new SpaceNode { Path = @"C:\ProgramData\NVIDIA Corporation\NVIDIA App\UpdateFramework", Name = "UpdateFramework", IsDirectory = true, Size = (long)(3.93 * gb) };

        List<SpaceNode> result = SpaceAnalyzer.RemoveNestedDuplicates(new[] { programData, nvidia, nvidiaApp, update });

        Assert.Contains(programData, result);
        Assert.Contains(nvidia, result);
        Assert.DoesNotContain(nvidiaApp, result);
        Assert.DoesNotContain(update, result);
    }
}

public class FormatTests
{
    [Theory]
    [InlineData(0, "0 Б")]
    [InlineData(512, "512 Б")]
    public void Bytes_formats_small_values(long input, string expected)
    {
        Assert.Equal(expected, Format.Bytes(input));
    }

    [Fact]
    public void Bytes_formats_gigabytes()
    {
        Assert.Contains("ГБ", Format.Bytes(5L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void Percent_formats_fraction()
    {
        Assert.Equal("50%", Format.Percent(0.5));
    }
}

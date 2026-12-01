using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.Tests;

/// <summary>
/// U-02 (t34): отказ вместо ложного успеха. Раньше несуществующий каталог, переданный как корень
/// анализа, обходился «как пустой» и заканчивался строкой «Готово: 0 Б · файлов 0 · папок 0».
/// Теперь ValidateScanTarget отказывает до обхода.
/// </summary>
public sealed class U02RefusalTests
{
    private static SpaceViewModel NewViewModel(string root)
    {
        var vm = new SpaceViewModel(new AppCatalog(), new AppLog(), new AppSettings());
        vm.DriveRoot = root;
        return vm;
    }

    [Fact]
    public void Missing_directory_is_refused_before_the_walk()
    {
        string missing = Path.Combine(
            Path.GetTempPath(),
            "spacesweeper-u02-" + Guid.NewGuid().ToString("N")[..8],
            "вложенная");

        SpaceViewModel vm = NewViewModel(missing);

        Assert.Equal("Папка недоступна: путь не существует", vm.ValidateScanTarget());
    }

    [Fact]
    public void File_path_is_not_a_scan_root()
    {
        string file = Path.Combine(Path.GetTempPath(), "spacesweeper-u02-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        File.WriteAllText(file, "x");
        try
        {
            SpaceViewModel vm = NewViewModel(file);

            Assert.Equal("Папка недоступна: путь не существует", vm.ValidateScanTarget());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Existing_directory_passes_the_check()
    {
        SpaceViewModel vm = NewViewModel(Path.GetTempPath());

        Assert.Null(vm.ValidateScanTarget());
    }

    [Fact]
    public void Empty_root_asks_to_pick_a_drive_first()
    {
        SpaceViewModel vm = NewViewModel(string.Empty);

        Assert.Equal("Сначала выберите диск", vm.ValidateScanTarget());
    }
}

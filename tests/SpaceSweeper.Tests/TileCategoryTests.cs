using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Models;

namespace SpaceSweeper.Tests;

/// <summary>
/// F-1 (t38): имена категорий приходят из одного места (<see cref="CategoryNames"/>), поэтому
/// плитка и строка списка не могут назвать одну категорию по-разному; строка списка перечитывает
/// категорию после классификации дерева (список строится раньше классификации).
/// </summary>
public sealed class TileCategoryTests
{
    [Fact]
    public void Every_category_has_a_title_and_a_tile_colour()
    {
        foreach (SpaceCategory category in Enum.GetValues<SpaceCategory>())
        {
            bool described = SpaceViewModel.TryDescribeTile(category, out string title, out string color);

            Assert.True(described, $"{category}: плитка не описана");
            Assert.False(string.IsNullOrWhiteSpace(title), $"{category}: пустая подпись плитки");
            Assert.False(string.IsNullOrWhiteSpace(color), $"{category}: пустой цвет полоски");
            Assert.StartsWith("#", color);
        }
    }

    [Fact]
    public void Tile_order_covers_all_categories_exactly_once()
    {
        IReadOnlyList<SpaceCategory> order = SpaceViewModel.TileCategories;

        Assert.Equal(Enum.GetValues<SpaceCategory>().Length, order.Count);
        Assert.Equal(order.Count, order.Distinct().Count());
        Assert.Contains(SpaceCategory.System, order);
    }

    [Fact]
    public void System_category_is_named_in_russian()
    {
        Assert.Equal("Системное", CategoryNames.Of(SpaceCategory.System));
    }

    [Fact]
    public void Tile_titles_and_list_titles_come_from_one_source()
    {
        foreach (SpaceCategory category in Enum.GetValues<SpaceCategory>())
        {
            SpaceViewModel.TryDescribeTile(category, out string tileTitle, out _);
            string listTitle = CategoryNames.Of(category);

            Assert.Equal(listTitle, tileTitle);
        }
    }

    [Fact]
    public void List_row_re_reads_the_category_after_classification()
    {
        // Список строится на первом этапе анализа, до классификации: у C:\Windows в этот момент
        // ещё Other. Классификация проставляет System позже, и строка обязана это увидеть.
        var node = new SpaceNode { Path = @"C:\Windows", Name = "Windows", IsDirectory = true, Size = 1024 };
        var item = new TopItemViewModel(node);

        Assert.Equal("Прочее", item.CategoryText);

        node.Category = SpaceCategory.System;
        item.RefreshCategory();

        Assert.Equal("Системное", item.CategoryText);
        Assert.Equal("Системное", item.DetailText);
    }

    [Fact]
    public void Filters_use_the_same_names_and_include_the_system_category()
    {
        var vm = new SpaceViewModel(new Core.Services.AppCatalog(), new Core.Services.AppLog(),
            new Core.Services.AppSettings());

        Assert.Equal("Все", vm.Filters[0]);
        Assert.Contains("Системное", vm.Filters);
        Assert.Equal(vm.Filters.Length, vm.Filters.Distinct().Count());
        Assert.Equal(SpaceViewModel.TileCategories.Count + 1, vm.Filters.Length);

        foreach (string name in vm.Filters.Skip(1))
            Assert.Contains(name, CategoryNames.All.Values);
    }
}

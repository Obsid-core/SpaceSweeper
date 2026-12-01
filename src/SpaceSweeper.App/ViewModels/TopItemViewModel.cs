using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.ViewModels;

/// <summary>Элемент списка «что занимает больше всего».</summary>
/// <remarks>
/// F-1 (t38): список строится на первом этапе анализа — ДО классификации дерева по категориям,
/// поэтому подпись категории у уже созданной строки могла остаться до-классификационной
/// («Прочее» у системных папок). Подпись берётся из общего источника имён
/// <see cref="CategoryNames"/>, а после классификации SpaceViewModel зовёт
/// <see cref="RefreshCategory"/>, чтобы строка перечитала категорию.
/// </remarks>
public sealed class TopItemViewModel : Mvvm.ObservableObject
{
    public TopItemViewModel(SpaceNode node)
    {
        Node = node;
        Path = node.Path;
    }

    public SpaceNode Node { get; }
    public string Path { get; }

    public string Name => Node.ProductName ?? Node.Name;
    public string PathText => Path;
    public string SizeText => Core.Util.Format.Bytes(Node.Size);
    public long Size => Node.Size;

    /// <summary>
    /// F-1 (t38): подпись категории берётся из общего источника имён — своего словаря здесь
    /// больше нет. Именно расхождение двух словарей показывало C:\Windows как «Прочее».
    /// </summary>
    public string CategoryText => CategoryNames.Of(Node.Category);

    /// <summary>
    /// F-1 (t38): строку создали до классификации дерева, поэтому после классификации её надо
    /// перечитать (иначе подпись останется до-классификационной). Зовётся из SpaceViewModel
    /// сразу после классификации; публичный — чтобы это можно было проверить тестом.
    /// </summary>
    public void RefreshCategory()
    {
        OnPropertyChanged(nameof(CategoryText));
        OnPropertyChanged(nameof(DetailText));
    }

    public string DetailText => Node.Category switch
    {
        SpaceCategory.Games when Node.Owner is not null => $"{CategoryText} · {Node.Owner}",
        _ => CategoryText
    };

    public string ShareText => Core.Util.Format.Percent(Node.SizeFraction);

    public bool IsDirectory => Node.IsDirectory;
}

/// <summary>Плитка категории в карте места.</summary>
public sealed class CategoryTile
{
    public required string Title { get; init; }
    public required string SizeText { get; init; }
    public required string ShareText { get; init; }
    public required long Size { get; init; }
    public required string Color { get; init; }
    public required string Key { get; init; }
}

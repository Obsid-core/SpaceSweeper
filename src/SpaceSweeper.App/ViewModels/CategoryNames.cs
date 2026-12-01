using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.ViewModels;

/// <summary>
/// F-1 (t38): единственный источник русских имён категорий.
///
/// До этой правки имена жили в двух независимых словарях — в <see cref="SpaceViewModel"/>
/// (подписи плиток) и в <see cref="TopItemViewModel"/> (подписи строк списка «что занимает
/// больше всего»). Словари разошлись: в системном режиме строка C:\Windows в списке
/// показывалась как «Прочее», хотя в суммах по категориям те же байты учитывались
/// как «Системное». Теперь имя для любой категории берётся отсюда, поэтому плитка и строка
/// списка не могут назвать одну категорию по-разному.
/// </summary>
public static class CategoryNames
{
    /// <summary>Имя категории, когда она в перечислении не описана.</summary>
    public const string Fallback = "Прочее";

    private static readonly Dictionary<SpaceCategory, string> Names = new()
    {
        [SpaceCategory.Games] = "Игры",
        [SpaceCategory.Applications] = "Программы",
        [SpaceCategory.Videos] = "Видео",
        [SpaceCategory.Documents] = "Документы",
        [SpaceCategory.Pictures] = "Изображения",
        [SpaceCategory.Music] = "Музыка",
        [SpaceCategory.Downloads] = "Загрузки",
        [SpaceCategory.Desktop] = "Рабочий стол",
        [SpaceCategory.Caches] = "Кэши и мусор",
        [SpaceCategory.System] = "Системное",
        [SpaceCategory.Other] = Fallback
    };

    /// <summary>Русское имя категории для интерфейса (по умолчанию «Прочее»).</summary>
    public static string Of(SpaceCategory category) =>
        Names.TryGetValue(category, out string? name) ? name : Fallback;

    /// <summary>Все известные имена категорий — для самопроверки и списка фильтров.</summary>
    public static IReadOnlyDictionary<SpaceCategory, string> All => Names;
}

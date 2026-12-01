using System.Windows.Media;
using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.Themes;

internal static class CategoryPalette
{
    private static readonly IReadOnlyDictionary<SpaceCategory, Color> Colors = new Dictionary<SpaceCategory, Color>
    {
        [SpaceCategory.Games] = Color.FromRgb(0x86, 0xAA, 0x91),
        [SpaceCategory.Applications] = Color.FromRgb(0x93, 0x6F, 0x9B),
        [SpaceCategory.Videos] = Color.FromRgb(0xBD, 0x81, 0x97),
        [SpaceCategory.Documents] = Color.FromRgb(0x76, 0xA6, 0x9F),
        [SpaceCategory.Pictures] = Color.FromRgb(0xBD, 0x92, 0x7B),
        [SpaceCategory.Music] = Color.FromRgb(0xA0, 0xAC, 0x77),
        [SpaceCategory.Downloads] = Color.FromRgb(0xBE, 0xA7, 0x74),
        [SpaceCategory.Desktop] = Color.FromRgb(0x7C, 0x92, 0xA1),
        [SpaceCategory.Caches] = Color.FromRgb(0xB6, 0x78, 0x79),
        [SpaceCategory.System] = Color.FromRgb(0x64, 0x56, 0x6C),
        [SpaceCategory.Other] = Color.FromRgb(0x80, 0x6F, 0x7E)
    };

    public static bool TryGetColor(SpaceCategory category, out Color color) => Colors.TryGetValue(category, out color);

    public static Color GetColor(SpaceCategory category) => Colors.GetValueOrDefault(category, Colors[SpaceCategory.Other]);
}

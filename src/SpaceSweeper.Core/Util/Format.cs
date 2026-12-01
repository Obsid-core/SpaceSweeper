using System.Globalization;

namespace SpaceSweeper.Core.Util;

/// <summary>Форматирование размеров и чисел для интерфейса.</summary>
public static class Format
{
    private static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };

    public static string Bytes(long bytes)
    {
        if (bytes <= 0) return "0 Б";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        string format = value >= 100 || unit == 0 ? "0" : value >= 10 ? "0.0" : "0.00";
        return value.ToString(format, CultureInfo.CurrentCulture) + " " + Units[unit];
    }

    public static string Count(long count) => count.ToString("N0", CultureInfo.CurrentCulture);

    public static string Percent(double fraction) =>
        (fraction * 100).ToString(fraction >= 0.1 ? "0" : "0.0", CultureInfo.CurrentCulture) + "%";
}

using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SpaceSweeper.Core.Services;

/// <summary>Читает размер хранилища теневых копий (точки восстановления) через vssadmin.</summary>
public static class ShadowStorage
{
    public static (long Size, long Count, string Note) Measure()
    {
        try
        {
            (int exitCode, string output) = Run("vssadmin.exe", "list shadowstorage");

            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                return (0, 0, "Нужны права администратора для чтения хранилища теневых копий");

            // Пример строки: "Используемый объем хранилища: 1,24 ГБ (1%)"
            long total = 0;
            foreach (Match match in Regex.Matches(output, @"([\d.,]+)\s*(Б|КБ|МБ|ГБ|ТБ)", RegexOptions.IgnoreCase))
            {
                total += ParseSize(match.Groups[1].Value, match.Groups[2].Value);
            }

            (int countExit, string countOutput) = Run("vssadmin.exe", "list shadows");
            int count = Regex.Matches(countOutput, @"Теневая копия|Shadow Copy", RegexOptions.IgnoreCase).Count;

            string note = total > 0
                ? "Требуются права администратора для удаления"
                : "Точки восстановления не занимают места";

            return (total, count, note);
        }
        catch
        {
            return (0, 0, "Не удалось прочитать хранилище теневых копий");
        }
    }

    private static long ParseSize(string number, string unit)
    {
        string normalized = number.Replace(" ", string.Empty).Replace('.', ',');
        double value = double.TryParse(normalized.Replace(',', '.'),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;

        return unit.ToUpperInvariant() switch
        {
            "Б" or "B" => (long)value,
            "КБ" or "KB" => (long)(value * 1024),
            "МБ" or "MB" => (long)(value * 1024 * 1024),
            "ГБ" or "GB" => (long)(value * 1024 * 1024 * 1024),
            "ТБ" or "TB" => (long)(value * 1024L * 1024 * 1024 * 1024),
            _ => 0
        };
    }

    private static (int ExitCode, string Output) Run(string file, string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null) return (-1, string.Empty);

        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);
        return (process.HasExited ? process.ExitCode : -1, output);
    }
}

/// <summary>Определяет размер файла гибернации и файла подкачки.</summary>
public static class HibernationFile
{
    public static (long Size, string Note) Measure()
    {
        long total = 0;
        var parts = new List<string>();

        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        foreach (string name in new[] { "hiberfil.sys", "swapfile.sys", "pagefile.sys" })
        {
            string path = Path.Combine(systemDrive, name);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                total += info.Length;
                parts.Add($"{name} — {Util.Format.Bytes(info.Length)}");
            }
            catch
            {
                // Файлы подкачки скрыты от обычного чтения — это ожидаемо без прав администратора.
            }
        }

        if (parts.Count == 0)
            return (0, "Файлы гибернации и подкачки не найдены или недоступны без прав администратора");

        return (total, string.Join(", ", parts));
    }
}

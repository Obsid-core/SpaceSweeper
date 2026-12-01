using System.Text.Json;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

/// <summary>Пользовательские настройки, которые сохраняются между запусками.</summary>
public sealed class AppSettings
{
    /// <summary>Папки, которые приложение не сканирует и не чистит.</summary>
    public List<string> ExcludedFolders { get; set; } = new();

    /// <summary>Показывать системные каталоги в карте места (по умолчанию выключено).</summary>
    public bool IncludeSystemInMap { get; set; }

    /// <summary>Перемещать удаляемое в корзину.</summary>
    public bool UseRecycleBin { get; set; } = true;

    public bool UseLightTheme { get; set; }

    public double SidebarWidth { get; set; } = 248;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpaceSweeper", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            string json = File.ReadAllText(FilePath);
            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json);
            return loaded ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Настройки не должны мешать работе.
        }
    }

    /// <summary>Путь попадает в пользовательские исключения.</summary>
    public bool IsExcluded(string path)
    {
        if (ExcludedFolders.Count == 0) return false;
        string normalized = Paths.Normalize(path);
        if (normalized.Length == 0) return false;

        foreach (string folder in ExcludedFolders)
        {
            string excluded = Paths.Normalize(folder);
            if (excluded.Length == 0) continue;
            if (normalized.Equals(excluded, StringComparison.Ordinal)) return true;
            if (normalized.StartsWith(excluded + "\\", StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>Добавляет папку в исключения, если её ещё нет.</summary>
    public bool AddExclusion(string path)
    {
        string expanded = Paths.Expand(path);
        if (string.IsNullOrWhiteSpace(expanded) || !Directory.Exists(expanded)) return false;

        string normalized = Paths.Normalize(expanded);
        if (ExcludedFolders.Any(e => Paths.Normalize(e) == normalized)) return false;

        ExcludedFolders.Add(Paths.TrimTrailingSlash(expanded));
        Save();
        return true;
    }

    public bool RemoveExclusion(string path)
    {
        string normalized = Paths.Normalize(path);
        int index = ExcludedFolders.FindIndex(e => Paths.Normalize(e) == normalized);
        if (index < 0) return false;

        ExcludedFolders.RemoveAt(index);
        Save();
        return true;
    }
}

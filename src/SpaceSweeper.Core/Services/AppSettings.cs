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
    public bool UseRecycleBin
    {
        get => _useRecycleBin;
        set
        {
            if (_useRecycleBin == value) return;
            _useRecycleBin = value;
            UseRecycleBinChanged?.Invoke();
        }
    }

    private bool _useRecycleBin = true;
    public event Action? UseRecycleBinChanged;
    public event Action? ExclusionsChanged;

    public bool UseLightTheme { get; set; }
    public string? Theme { get; set; }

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
        string normalized = Paths.NormalizeForCleanup(path);
        return ExcludedFolders.Any(folder => Paths.IsUnderNormalized(normalized, NormalizeExclusion(folder)));
    }

    internal bool ContainsExclusion(string directory)
    {
        if (ExcludedFolders.Count == 0) return false;
        string normalized = Paths.NormalizeForCleanup(directory);
        return ExcludedFolders.Any(folder => Paths.IsUnderNormalized(NormalizeExclusion(folder), normalized));
    }

    private static string NormalizeExclusion(string path) => Paths.NormalizeForCleanup(Paths.Expand(path));

    /// <summary>Добавляет папку в исключения, если её ещё нет.</summary>
    public bool AddExclusion(string path)
    {
        string expanded = Paths.Expand(path);
        if (string.IsNullOrWhiteSpace(expanded) || !Directory.Exists(expanded)) return false;

        string normalized = NormalizeExclusion(expanded);
        if (ExcludedFolders.Any(e => NormalizeExclusion(e) == normalized)) return false;

        ExcludedFolders = [.. ExcludedFolders, Paths.TrimTrailingSlash(expanded)];
        Save();
        ExclusionsChanged?.Invoke();
        return true;
    }

    public bool RemoveExclusion(string path)
    {
        string normalized = NormalizeExclusion(path);
        int index = ExcludedFolders.FindIndex(e => NormalizeExclusion(e) == normalized);
        if (index < 0) return false;

        ExcludedFolders = ExcludedFolders.Where((_, position) => position != index).ToList();
        Save();
        ExclusionsChanged?.Invoke();
        return true;
    }
}

using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.App.ViewModels;

/// <summary>
/// Настройки приложения. Флажки переключаются командами, а не двусторонней привязкой:
/// иначе WPF пишет значение в настройки уже при открытии окна и тихо меняет их пользователю.
/// </summary>
public sealed class SettingsViewModel : Mvvm.ObservableObject
{
    private readonly AppSettings _settings;
    private readonly AppLog _log;
    private string _statusText = string.Empty;

    public SettingsViewModel(AppSettings settings, AppLog log)
    {
        _settings = settings;
        _log = log;
        _settings.UseRecycleBinChanged += () => OnPropertyChanged(nameof(UseRecycleBin));

        AddFolderCommand = new Mvvm.RelayCommand(_ => AddFolder());
        RemoveFolderCommand = new Mvvm.RelayCommand(RemoveFolder, p => p is string);
        OpenDataFolderCommand = new Mvvm.RelayCommand(_ => OpenDataFolder());
        ToggleRecycleBinCommand = new Mvvm.RelayCommand(_ => ToggleRecycleBin());
        ToggleIncludeSystemCommand = new Mvvm.RelayCommand(_ => ToggleIncludeSystem());

        ReloadList();
    }

    public ObservableCollection<string> ExcludedFolders { get; } = new();

    public Mvvm.RelayCommand AddFolderCommand { get; }
    public Mvvm.RelayCommand RemoveFolderCommand { get; }
    public Mvvm.RelayCommand OpenDataFolderCommand { get; }
    public Mvvm.RelayCommand ToggleRecycleBinCommand { get; }
    public Mvvm.RelayCommand ToggleIncludeSystemCommand { get; }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>Только чтение для интерфейса; менять — командой.</summary>
    public bool UseRecycleBin => _settings.UseRecycleBin;

    /// <summary>Только чтение для интерфейса; менять — командой.</summary>
    public bool IncludeSystemInMap => _settings.IncludeSystemInMap;

    public string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceSweeper");

    public string LogPath => _log.FilePath;

    private void ToggleRecycleBin()
    {
        _settings.UseRecycleBin = !_settings.UseRecycleBin;
        _settings.Save();
        _log.Write("settings", $"UseRecycleBin -> {_settings.UseRecycleBin}");
        StatusText = _settings.UseRecycleBin
            ? "Файлы перемещаются в корзину — их можно восстановить"
            : "Внимание: файлы удаляются безвозвратно";
    }

    private void ToggleIncludeSystem()
    {
        _settings.IncludeSystemInMap = !_settings.IncludeSystemInMap;
        _settings.Save();
        OnPropertyChanged(nameof(IncludeSystemInMap));
        _log.Write("settings", $"IncludeSystemInMap -> {_settings.IncludeSystemInMap}");
        StatusText = _settings.IncludeSystemInMap
            ? "Системные каталоги будут показаны в карте места"
            : "Системные каталоги скрыты";
    }

    private void ReloadList()
    {
        ExcludedFolders.Clear();
        foreach (string folder in _settings.ExcludedFolders)
            ExcludedFolders.Add(folder);

        StatusText = ExcludedFolders.Count == 0
            ? "Исключений нет. Приложение сканирует весь диск, кроме системных файлов."
            : $"Исключений: {ExcludedFolders.Count}";
    }

    private void AddFolder()
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Папка, которую не нужно сканировать и чистить",
                Multiselect = false
            };

            if (dialog.ShowDialog() != true) return;

            if (_settings.AddExclusion(dialog.FolderName))
            {
                ReloadList();
                StatusText = "Добавлено в исключения: " + dialog.FolderName;
            }
            else
            {
                StatusText = "Эта папка уже в исключениях или недоступна";
            }
        }
        catch (Exception ex)
        {
            _log.Write("settings-add-error", ex.Message);
            StatusText = "Не удалось добавить папку: " + ex.Message;
        }
    }

    private void RemoveFolder(object? parameter)
    {
        if (parameter is not string folder) return;
        if (_settings.RemoveExclusion(folder))
        {
            ReloadList();
            StatusText = "Исключение снято: " + folder;
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DataFolder)
            {
                UseShellExecute = true
            });
        }
        catch { }
    }
}

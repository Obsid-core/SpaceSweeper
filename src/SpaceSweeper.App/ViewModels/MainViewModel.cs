using System.Windows;
using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.App;

public sealed class MainViewModel : Mvvm.ObservableObject
{
    private readonly App _app;
    private string _activePage = "drives";
    private string _adminText = string.Empty;
    private bool _isAdmin;

    public MainViewModel(App app)
    {
        _app = app;

        Drives = new DrivesViewModel();
        Drives.Refresh();

        Space = new SpaceViewModel(app.Catalog, app.Log, app.Settings);

        // U-10: обе вкладки очистки делят один кэш измерений — переключение страниц и повторное
        // нажатие «Анализировать» больше не запускают второй проход по тем же местам.
        CleanupMeasurementCache measurementCache = new();
        Recommended = new CleanupViewModel(recommended: true, app.Log, app.Settings, measurementCache);
        Advanced = new CleanupViewModel(recommended: false, app.Log, app.Settings, measurementCache);
        SettingsPage = new SettingsViewModel(app.Settings, app.Log);

        NavigateCommand = new Mvvm.RelayCommand(p => ActivePage = p as string ?? "drives");
        RefreshDrivesCommand = new Mvvm.RelayCommand(_ => Drives.Refresh());
        RestartAsAdminCommand = new Mvvm.AsyncRelayCommand(RestartAsAdminAsync, () => !IsAdmin);
        OpenLogCommand = new Mvvm.RelayCommand(OpenLog);

        IsAdmin = DriveService.IsRunningAsAdmin();
        AdminText = IsAdmin ? "Права администратора" : "Обычный режим";

        // Диск выбирается сразу, чтобы кнопка «Сканировать» была активна без лишних действий.
        Drives.SelectedDrive = Drives.Drives.FirstOrDefault(d => d.IsSystem) ?? Drives.Drives.FirstOrDefault();
        Space.DriveRoot = Drives.SelectedDrive?.Root ?? string.Empty;
        Drives.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DrivesViewModel.SelectedDrive))
                Space.DriveRoot = Drives.SelectedDrive?.Root ?? string.Empty;
        };

        // Каталог игр и программ читается в фоне, чтобы окно открывалось мгновенно.
        _ = LoadCatalogAsync();
    }

    private async Task LoadCatalogAsync()
    {
        try
        {
            await Space.RefreshCatalogAsync();
        }
        catch (Exception ex)
        {
            _app.Log.Write("catalog-error", ex.Message);
        }
    }

    public DrivesViewModel Drives { get; }
    public SpaceViewModel Space { get; }
    public CleanupViewModel Recommended { get; }
    public CleanupViewModel Advanced { get; }
    public SettingsViewModel SettingsPage { get; }

    public Mvvm.RelayCommand NavigateCommand { get; }
    public Mvvm.RelayCommand RefreshDrivesCommand { get; }
    public Mvvm.AsyncRelayCommand RestartAsAdminCommand { get; }
    public Mvvm.RelayCommand OpenLogCommand { get; }

    public string ActivePage
    {
        get => _activePage;
        set
        {
            if (!SetProperty(ref _activePage, value)) return;
            OnPropertyChanged(nameof(IsDrivesPage));
            OnPropertyChanged(nameof(IsRecommendedPage));
            OnPropertyChanged(nameof(IsAdvancedPage));
        }
    }

    public bool IsDrivesPage => ActivePage == "drives";
    public bool IsRecommendedPage => ActivePage == "recommended";
    public bool IsAdvancedPage => ActivePage == "advanced";

    internal AppTheme CurrentTheme => _app.CurrentTheme;
    public bool IsLightTheme => CurrentTheme == AppTheme.Light;
    public string ThemeName => CurrentTheme switch
    {
        AppTheme.Light => "Светлая",
        AppTheme.Turquoise => "Бирюзовая",
        _ => "Тёмная"
    };

    internal void SelectTheme(AppTheme theme)
    {
        if (theme == CurrentTheme) return;

        _app.ApplyTheme(theme);
        _app.Settings.Theme = theme.ToString();
        _app.Settings.UseLightTheme = theme == AppTheme.Light;
        _app.Settings.Save();
        OnPropertyChanged(nameof(CurrentTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(ThemeName));
    }

    public bool IsAdmin
    {
        get => _isAdmin;
        private set
        {
            if (!SetProperty(ref _isAdmin, value)) return;
            OnPropertyChanged(nameof(ShowAdminButton));
            RestartAsAdminCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowAdminButton => !IsAdmin;

    public string AdminText
    {
        get => _adminText;
        private set => SetProperty(ref _adminText, value);
    }

    public string ReleaseVersion { get; } = GetReleaseVersion();
    public string VersionText => $"SpaceSweeper {ReleaseVersion}";

    private static string GetReleaseVersion()
    {
        Version version = typeof(MainViewModel).Assembly.GetName().Version!;
        return version.ToString(version.Build > 0 ? 3 : 2);
    }

    /// <summary>Ссылка на окно — нужна самопроверке интерфейса.</summary>
    public MainWindow? MainWindow { get; internal set; }

    private Task RestartAsAdminAsync()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return Task.CompletedTask;

            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            };

            System.Diagnostics.Process.Start(psi);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _app.Log.Write("admin-restart-error", ex.Message);
            MessageBox.Show("Не удалось перезапустить с правами администратора: " + ex.Message,
                "SpaceSweeper", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return Task.CompletedTask;
    }

    private void OpenLog()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_app.Log.FilePath)
            {
                UseShellExecute = true
            });
        }
        catch { }
    }
}

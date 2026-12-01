using Microsoft.Win32;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

/// <summary>Каталог правил очистки: рекомендуемые и дополнительные.</summary>
public static class CleanupRules
{
    public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string RoamingAppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static string WindowsDir => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Downloads => Path.Combine(UserProfile, "Downloads");
    public static string TempUser => Path.GetTempPath();

    /// <summary>Список категорий рекомендуемой очистки.</summary>
    public static List<CleanupCategory> BuildRecommended()
    {
        var list = new List<CleanupCategory>();

        list.Add(Category("browser-cache", "Кэш браузеров",
            "Временные файлы, кэш страниц и изображений в Chrome, Edge, Firefox, Opera, Yandex и Brave. " +
            "Браузеры работают чуть медленнее при первом запуске, история и пароли не затрагиваются.",
            true, RiskLevel.Low, BrowserCachePaths()));

        list.Add(Category("user-temp", "Временные файлы программ",
            "Каталог %TEMP%: промежуточные файлы установщиков, распаковки архивов и приложений. " +
            "Закрытые программы эти файлы уже не используют.",
            true, RiskLevel.Low, new[] { TempUser, Path.Combine(WindowsDir, "Temp") }));

        list.Add(Category("windows-update-cache", "Кэш обновлений Windows",
            "Скачанные пакеты обновлений после установки. Если обновление не установилось, оно скачается заново.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(WindowsDir, "SoftwareDistribution", "Download"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "WER", "Temp"),
                Path.Combine(WindowsDir, "Logs", "CBS")
            }));

        list.Add(Category("thumbnail-cache", "Кэш эскизов и иконок",
            "Миниатюры предпросмотра в проводнике. Windows пересоздаст их при следующем просмотре папок.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer"),
                Path.Combine(LocalAppData, "Microsoft", "Windows", "Caches"),
                Path.Combine(LocalAppData, "IconCache"),
                Path.Combine(LocalAppData, "Microsoft", "Windows", "INetCache")
            }));

        list.Add(Category("shader-cache", "Кэш шейдеров видеокарт",
            "Скомпилированные шейдеры DirectX, NVIDIA и AMD. Игры соберут их заново — первый запуск будет дольше обычного.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(LocalAppData, "D3DSCache"),
                Path.Combine(LocalAppData, "NVIDIA", "DXCache"),
                Path.Combine(LocalAppData, "NVIDIA", "GLCache"),
                Path.Combine(LocalAppData, "AMD", "DxCache"),
                Path.Combine(LocalAppData, "AMD", "GLCache"),
                Path.Combine(LocalAppData, "AMD", "DxcCache"),
                Path.Combine(LocalAppData, "Intel", "ShaderCache")
            }));

        list.Add(Category("crash-dumps", "Отчёты об ошибках и дампы",
            "Файлы аварийных завершений программ. Нужны только для диагностики конкретного сбоя.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(LocalAppData, "CrashDumps"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "WER"),
                Path.Combine(UserProfile, "AppData", "Local", "Microsoft", "Windows", "WER")
            }));

        list.Add(Category("app-caches", "Кэши мессенджеров и стриминга",
            "Кэш Discord, Teams, Slack, Zoom, Spotify и Telegram. Переписка и аккаунты не затрагиваются.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(RoamingAppData, "Discord", "Cache"),
                Path.Combine(RoamingAppData, "Discord", "Code Cache"),
                Path.Combine(RoamingAppData, "Discord", "GPUCache"),
                Path.Combine(RoamingAppData, "Microsoft", "Teams", "Cache"),
                Path.Combine(RoamingAppData, "Microsoft", "Teams", "Code Cache"),
                Path.Combine(RoamingAppData, "Microsoft", "Teams", "GPUCache"),
                Path.Combine(LocalAppData, "Microsoft", "Teams", "Cache"),
                Path.Combine(LocalAppData, "Microsoft", "Teams", "Code Cache"),
                Path.Combine(LocalAppData, "Slack", "Cache"),
                Path.Combine(LocalAppData, "Slack", "Code Cache"),
                Path.Combine(LocalAppData, "Zoom", "data"),
                Path.Combine(LocalAppData, "Spotify", "Storage"),
                Path.Combine(RoamingAppData, "Telegram Desktop", "tdata", "user_data", "cache"),
                Path.Combine(LocalAppData, "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe", "LocalCache")
            }));

        list.Add(Category("office-cache", "Кэш Office и предпросмотра документов",
            "Кэш предпросмотра Office, шаблоны и временные файлы. Документы не удаляются.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(LocalAppData, "Microsoft", "Office", "16.0", "OfficeFileCache"),
                Path.Combine(LocalAppData, "Microsoft", "Office", "15.0", "OfficeFileCache"),
                Path.Combine(LocalAppData, "Microsoft", "Office", "UnsavedFiles"),
                Path.Combine(LocalAppData, "Microsoft", "Windows", "INetCache", "Content.MSO")
            }));

        list.Add(Category("package-caches", "Кэш пакетных менеджеров",
            "Кэш npm, pip, NuGet, Gradle, Maven, Cargo и Yarn. Пакеты скачаются заново при следующей сборке.",
            true, RiskLevel.Low, new[]
            {
                Path.Combine(LocalAppData, "npm-cache"),
                Path.Combine(LocalAppData, "pip", "Cache"),
                Path.Combine(UserProfile, ".nuget", "packages"),
                Path.Combine(UserProfile, ".gradle", "caches"),
                Path.Combine(UserProfile, ".m2", "repository"),
                Path.Combine(UserProfile, ".cargo", "registry", "cache"),
                Path.Combine(LocalAppData, "Yarn", "Cache"),
                Path.Combine(LocalAppData, "pnpm-store")
            }));

        list.Add(Category("recycle-bin", "Корзина",
            "Файлы, которые вы уже удалили. После очистки восстановить их будет нельзя.",
            true, RiskLevel.Medium, new[] { "::recyclebin" }));

        return list;
    }

    /// <summary>Категории дополнительной очистки — с повышенным риском.</summary>
    public static List<CleanupCategory> BuildAdvanced()
    {
        var list = new List<CleanupCategory>();

        list.Add(Category("windows-old", "Windows.old и прежние версии Windows",
            "Копия предыдущей системы. После удаления откатиться к прежней версии Windows будет невозможно.",
            false, RiskLevel.High, new[]
            {
                Path.Combine(Path.GetPathRoot(WindowsDir) ?? @"C:\", "Windows.old"),
                Path.Combine(Path.GetPathRoot(WindowsDir) ?? @"C:\", "$Windows.~BT"),
                Path.Combine(Path.GetPathRoot(WindowsDir) ?? @"C:\", "$Windows.~WS"),
                Path.Combine(Path.GetPathRoot(WindowsDir) ?? @"C:\", "$SysReset")
            }));

        list.Add(Category("restore-points", "Точки восстановления системы",
            "Снимки системы для отката. Удалив их, вы потеряете возможность восстановить Windows после сбоя.",
            false, RiskLevel.High, new[] { "::restorepoints" }));

        list.Add(Category("hibernation", "Файл гибернации и подкачки",
            "hiberfil.sys и swapfile.sys. Отключение гибернации освободит место, но пропадёт спящий режим.",
            false, RiskLevel.High, new[] { "::hibernation" }));

        list.Add(Category("winsxs", "Компоненты Windows (WinSxS)",
            "Резервные копии системных компонентов для отката обновлений. Очистка через DISM, откат станет невозможен.",
            false, RiskLevel.High, new[] { "::winsxs" }));

        list.Add(Category("prefetch", "Файлы Prefetch и журналы",
            "Данные для ускорения запуска программ. После очистки первые запуски будут чуть медленнее.",
            false, RiskLevel.Medium, new[]
            {
                Path.Combine(WindowsDir, "Prefetch"),
                Path.Combine(WindowsDir, "Minidump"),
                Path.Combine(WindowsDir, "Panther"),
                Path.Combine(ProgramData, "Microsoft", "Windows", "Diagnosis")
            }));

        list.Add(Category("old-downloads", "Старые файлы в «Загрузках»",
            "Файлы старше 30 дней в папке «Загрузки». Проверьте список перед удалением.",
            false, RiskLevel.Medium, new[] { "::olddownloads" }));

        list.Add(Category("large-files", "Большие файлы (свыше 1 ГБ)",
            "Крупные файлы, которые можно удалить вручную. Приложение покажет список — выбор за вами.",
            false, RiskLevel.Medium, new[] { "::largefiles" }));

        list.Add(Category("duplicates", "Дубликаты файлов",
            "Одинаковые файлы по содержимому. Поиск занимает время и показывает список перед удалением.",
            false, RiskLevel.Medium, new[] { "::duplicates" }));

        return list;
    }

    private static CleanupCategory Category(string id, string title, string description, bool recommended,
        RiskLevel risk, IEnumerable<string> paths)
    {
        var category = new CleanupCategory
        {
            Id = id,
            Title = title,
            Description = description,
            Recommended = recommended,
            Risk = risk
        };

        foreach (string path in paths)
        {
            string expanded = Paths.Expand(path);

            // Служебные маркеры (::recyclebin, ::largefiles) не раскрываются и остаются как есть.
            if (string.IsNullOrWhiteSpace(expanded) && !path.StartsWith("::", StringComparison.Ordinal))
                continue;

            string targetPath = path.StartsWith("::", StringComparison.Ordinal) ? path : expanded;
            string displayName = path.StartsWith("::", StringComparison.Ordinal)
                ? title
                : Paths.LeafName(expanded);

            category.Targets.Add(new CleanupTarget
            {
                Path = targetPath,
                DisplayName = displayName,
                Kind = CleanupKind.Files
            });
        }

        return category;
    }

    private static IEnumerable<string> BrowserCachePaths()
    {
        var paths = new List<string>();

        // Chromium-браузеры
        var chromium = new (string Name, string SubPath)[]
        {
            ("Chrome", Path.Combine(LocalAppData, "Google", "Chrome", "User Data")),
            ("Edge", Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data")),
            ("Brave", Path.Combine(LocalAppData, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Opera", Path.Combine(RoamingAppData, "Opera Software", "Opera Stable")),
            ("Opera GX", Path.Combine(RoamingAppData, "Opera Software", "Opera GX Stable")),
            ("Yandex", Path.Combine(LocalAppData, "Yandex", "YandexBrowser", "User Data")),
            ("Vivaldi", Path.Combine(LocalAppData, "Vivaldi", "User Data"))
        };

        string[] cacheSubdirs = { "Cache", "Code Cache", "GPUCache", "Service Worker\\CacheStorage" };

        foreach (var (_, basePath) in chromium)
        {
            if (!Directory.Exists(basePath)) continue;

            // Default + профили Profile 1..N
            var profiles = new List<string> { Path.Combine(basePath, "Default") };
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(basePath, "Profile *"))
                    profiles.Add(dir);
            }
            catch { }

            foreach (string profile in profiles)
            {
                foreach (string sub in cacheSubdirs)
                {
                    string full = Path.Combine(profile, sub);
                    if (Directory.Exists(full)) paths.Add(full);
                }
            }

            string shader = Path.Combine(basePath, "ShaderCache");
            if (Directory.Exists(shader)) paths.Add(shader);
        }

        // Firefox
        string firefoxProfiles = Path.Combine(LocalAppData, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(firefoxProfiles))
        {
            try
            {
                foreach (string profile in Directory.EnumerateDirectories(firefoxProfiles))
                {
                    string cache = Path.Combine(profile, "cache2");
                    if (Directory.Exists(cache)) paths.Add(cache);
                    string startup = Path.Combine(profile, "startupCache");
                    if (Directory.Exists(startup)) paths.Add(startup);
                }
            }
            catch { }
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Пути, которые приложение не тронет никогда.</summary>
    public static readonly string[] NeverTouch =
    {
        @"Windows\System32",
        @"Windows\SysWOW64",
        @"Windows\WinSxS",
        @"Windows\servicing",
        @"Windows\Boot",
        @"Windows\Fonts",
        @"Windows\DriverStore",
        @"Program Files\WindowsApps",
        @"Windows Defender",
        @"Users\Default",
        @"System Volume Information"
    };
}

using System.Text.Json;
using Microsoft.Win32;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

public sealed class InstalledGame
{
    public required string Name { get; init; }
    public required string InstallPath { get; init; }
    public string Launcher { get; init; } = "Неизвестно";
    public long SizeBytes { get; set; }
    public string? AppId { get; init; }
}

public sealed class InstalledApplication
{
    public required string Name { get; init; }
    public required string InstallLocation { get; init; }
    public string Publisher { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public long EstimatedSizeBytes { get; init; }
    public DateTime? LastUsed { get; set; }
    public bool IsGame { get; init; }
}

/// <summary>Находит установленные игры и приложения во всех известных лаунчерах и реестре.</summary>
public sealed class AppCatalog
{
    private readonly List<InstalledGame> _games = new();
    private readonly List<InstalledApplication> _apps = new();

    public IReadOnlyList<InstalledGame> Games => _games;
    public IReadOnlyList<InstalledApplication> Applications => _apps;

    /// <summary>Каталоги лаунчеров: всё внутри них считается игрой.</summary>
    public static readonly string[] LauncherFolderMarkers =
    {
        @"\steamapps\common",
        @"\steamapps\",
        @"\epic games\",
        @"\gog games\",
        @"\gog galaxy\games",
        @"\battle.net\games",
        @"\riot games\",
        @"\rockstar games\",
        @"\ubisoft\ubisoft game launcher\games",
        @"\ubisoft game launcher\games",
        @"\electronic arts\ea games",
        @"\ea games\",
        @"\xboxgames\",
        @"\windowsapps\",
        @"\games\",
        @"\game\"
    };

    /// <summary>Слова-подсказки в названии программы.</summary>
    private static readonly string[] GameNameHints =
    {
        "game", "игр", "valorant", "league of legends", "dota", "counter-strike", "cs2",
        "witcher", "warhammer", "helldivers", "aion", "minecraft", "roblox", "genshin",
        "warframe", "path of exile", "rust", "terraria", "grand theft auto", "rockstar"
    };

    public async Task BuildAsync(CancellationToken token = default)
    {
        await Task.Run(() =>
        {
            _games.Clear();
            _apps.Clear();

            Safe(ScanSteamLibraries);
            Safe(ScanEpicGames);
            Safe(ScanGogGalaxy);
            Safe(ScanBattleNet);
            Safe(ScanEaApp);
            Safe(ScanUbisoft);
            Safe(ScanXboxGames);
            Safe(ScanGenericLauncherFolders);
            Safe(ScanUninstallRegistry);

            DeduplicateGames();

            _apps.Sort((a, b) => b.EstimatedSizeBytes.CompareTo(a.EstimatedSizeBytes));
            _games.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        }, token).ConfigureAwait(false);
    }

    /// <summary>Убирает повторяющиеся записи об играх из реестра и лаунчеров.</summary>
    private void DeduplicateGames()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = _games.Count - 1; i >= 0; i--)
        {
            string key = Paths.Normalize(_games[i].InstallPath);
            if (key.Length == 0 || !seen.Add(key)) _games.RemoveAt(i);
        }
    }

    /// <summary>Ищет игры в стандартных папках лаунчеров на всех локальных дисках.</summary>
    private void ScanGenericLauncherFolders()
    {
        string[] relative =
        {
            "Riot Games",
            "Games",
            "Game",
            @"Program Files\Rockstar Games",
            @"Program Files (x86)\Rockstar Games",
            @"Program Files\Epic Games",
            @"Program Files (x86)\Epic Games"
        };

        foreach (string drive in FixedDrives())
        {
            foreach (string rel in relative)
            {
                string root = Path.Combine(drive, rel);
                if (!Directory.Exists(root)) continue;

                if (rel.Equals("Riot Games", StringComparison.OrdinalIgnoreCase))
                {
                    // Riot Vanguard — античит, а не игра.
                    foreach (string dir in SafeDirectories(root))
                    {
                        string name = Paths.LeafName(dir);
                        if (name.Contains("Vanguard", StringComparison.OrdinalIgnoreCase)) continue;
                        AddGame(name, dir, "Riot Games");
                    }

                    continue;
                }

                foreach (string dir in SafeDirectories(root))
                    AddGame(Paths.LeafName(dir), dir, "Игровая папка");
            }
        }
    }

    private static IEnumerable<string> FixedDrives()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { return Array.Empty<string>(); }

        return drives
            .Where(d => d.DriveType == DriveType.Fixed)
            .Select(d => d.Name)
            .ToArray();
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        try { return Directory.EnumerateDirectories(root).ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Записи, которые являются лаунчерами или служебными пакетами, а не играми.</summary>
    private static readonly string[] NotGames =
    {
        "riot client", "riot vanguard", "steam", "steamworks shared", "epic games launcher",
        "battle.net", "gog galaxy", "ubisoft connect", "ea app", "origin", "xbox app"
    };

    private void AddGame(string name, string path, string launcher)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (NotGames.Any(n => name.Trim().Equals(n, StringComparison.OrdinalIgnoreCase))) return;
        _games.Add(new InstalledGame { Name = name, InstallPath = path, Launcher = launcher });
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch { }
    }

    #region Steam

    private void ScanSteamLibraries()
    {
        var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string steamRoot in SteamRoots())
        {
            libraryFolders.Add(steamRoot);
            string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;

            try
            {
                string text = File.ReadAllText(vdf);
                foreach (string path in ExtractVdfPaths(text))
                {
                    if (Directory.Exists(path)) libraryFolders.Add(path);
                }
            }
            catch { }
        }

        foreach (string library in libraryFolders)
        {
            string appsDir = Path.Combine(library, "steamapps");
            if (!Directory.Exists(appsDir)) continue;

            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(appsDir, "appmanifest_*.acf"); }
            catch { continue; }

            foreach (string manifest in manifests)
            {
                try
                {
                    string content = File.ReadAllText(manifest);
                    string? name = ExtractAcfValue(content, "name");
                    string? installDir = ExtractAcfValue(content, "installdir");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installDir)) continue;

                    string fullPath = Path.Combine(appsDir, "common", installDir);
                    if (!Directory.Exists(fullPath)) continue;

                    string? appId = Path.GetFileNameWithoutExtension(manifest)?.Replace("appmanifest_", "");
                    _games.Add(new InstalledGame
                    {
                        Name = name,
                        InstallPath = fullPath,
                        Launcher = "Steam",
                        AppId = appId
                    });
                }
                catch { }
            }
        }
    }

    private static IEnumerable<string> SteamRoots()
    {
        var roots = new List<string>();
        foreach (string sub in new[] { @"SOFTWARE\WOW6432Node\Valve\Steam", @"SOFTWARE\Valve\Steam" })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(sub);
                if (key?.GetValue("InstallPath") is string path && Directory.Exists(path))
                    roots.Add(path);
            }
            catch { }
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (key?.GetValue("SteamPath") is string userPath)
            {
                string normalized = userPath.Replace('/', '\\');
                if (Directory.Exists(normalized)) roots.Add(normalized);
            }
        }
        catch { }

        foreach (string candidate in new[]
                 {
                     @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam",
                     @"D:\Steam", @"D:\SteamLibrary", @"E:\SteamLibrary", @"D:\Games\Steam"
                 })
        {
            if (Directory.Exists(candidate)) roots.Add(candidate);
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ExtractVdfPaths(string text)
    {
        // "path"		"D:\\SteamLibrary"
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("\"path\"", StringComparison.OrdinalIgnoreCase)) continue;
            int firstQuote = trimmed.IndexOf('"', 6);
            if (firstQuote < 0) continue;
            int secondQuote = trimmed.IndexOf('"', firstQuote + 1);
            if (secondQuote < 0) continue;
            string value = trimmed.Substring(firstQuote + 1, secondQuote - firstQuote - 1).Replace(@"\\", @"\");
            if (!string.IsNullOrWhiteSpace(value)) yield return value;
        }
    }

    private static string? ExtractAcfValue(string content, string key)
    {
        string marker = "\"" + key + "\"";
        int index = content.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        int firstQuote = content.IndexOf('"', index + marker.Length);
        if (firstQuote < 0) return null;
        int secondQuote = content.IndexOf('"', firstQuote + 1);
        if (secondQuote < 0) return null;
        return content.Substring(firstQuote + 1, secondQuote - firstQuote - 1);
    }

    #endregion

    #region Epic / GOG / Battle.net / EA / Ubisoft

    private void ScanEpicGames()
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string manifests = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests)) return;

        foreach (string file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                JsonElement root = doc.RootElement;
                string? name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
                string? location = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location)) continue;
                if (!Directory.Exists(location)) continue;

                _games.Add(new InstalledGame
                {
                    Name = name,
                    InstallPath = location,
                    Launcher = "Epic Games",
                    AppId = root.TryGetProperty("AppName", out var a) ? a.GetString() : null
                });
            }
            catch { }
        }
    }

    private void ScanGogGalaxy()
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string registryPath = Path.Combine(programData, "GOG.com", "Galaxy", "storage", "galaxy-2.0.db");
        if (!File.Exists(registryPath)) return;

        // Простой разбор: ищем пути установки в бинарной базе Galaxy.
        try
        {
            byte[] data = File.ReadAllBytes(registryPath);
            string text = System.Text.Encoding.UTF8.GetString(data);
            foreach (string segment in text.Split('\0'))
            {
                if (segment.Length < 8 || segment.Length > 260) continue;
                if (!segment.Contains(@":\", StringComparison.Ordinal)) continue;
                if (!Directory.Exists(segment)) continue;
                _games.Add(new InstalledGame
                {
                    Name = Paths.LeafName(segment),
                    InstallPath = segment,
                    Launcher = "GOG Galaxy"
                });
            }
        }
        catch { }
    }

    private void ScanBattleNet()
    {
        foreach (string root in new[] { @"C:\Program Files (x86)\Battle.net", @"C:\Program Files\Battle.net" })
        {
            string games = Path.Combine(root, "Games");
            if (!Directory.Exists(games)) continue;
            foreach (string dir in Directory.EnumerateDirectories(games))
            {
                _games.Add(new InstalledGame
                {
                    Name = Paths.LeafName(dir),
                    InstallPath = dir,
                    Launcher = "Battle.net"
                });
            }
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string bnetData = Path.Combine(programData, "Battle.net", "Agent", "product.db");
        if (!File.Exists(bnetData)) return;

        try
        {
            string text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(bnetData));
            foreach (string segment in text.Split('\0'))
            {
                if (!segment.Contains(@":\", StringComparison.Ordinal)) continue;
                if (!Directory.Exists(segment)) continue;
                if (segment.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)) continue;
                _games.Add(new InstalledGame
                {
                    Name = Paths.LeafName(segment),
                    InstallPath = segment,
                    Launcher = "Battle.net"
                });
            }
        }
        catch { }
    }

    private void ScanEaApp()
    {
        foreach (string root in new[]
                 {
                     @"C:\Program Files\Electronic Arts\EA Games",
                     @"C:\Program Files (x86)\Electronic Arts\EA Games",
                     @"C:\Program Files\EA Games", @"C:\Program Files (x86)\EA Games"
                 })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                _games.Add(new InstalledGame
                {
                    Name = Paths.LeafName(dir),
                    InstallPath = dir,
                    Launcher = "EA App"
                });
            }
        }
    }

    private void ScanUbisoft()
    {
        foreach (string root in new[]
                 {
                     @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games",
                     @"C:\Program Files\Ubisoft\Ubisoft Game Launcher\games"
                 })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                _games.Add(new InstalledGame
                {
                    Name = Paths.LeafName(dir),
                    InstallPath = dir,
                    Launcher = "Ubisoft Connect"
                });
            }
        }
    }

    private void ScanXboxGames()
    {
        // Microsoft Store / Game Pass игры: WindowsApps недоступен для прямого обхода,
        // поэтому берём список из реестра и вычисляем размер через API томов.
        const string packageKey = @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(packageKey);
            if (root is null) return;

            foreach (string sub in root.GetSubKeyNames())
            {
                try
                {
                    using var pkg = root.OpenSubKey(sub);
                    if (pkg is null) continue;
                    if (pkg.GetValue("PackageRootFolder") is not string folder) continue;
                    if (!folder.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Directory.Exists(folder)) continue;

                    string name = sub.Split('_')[0];
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    _games.Add(new InstalledGame
                    {
                        Name = name,
                        InstallPath = folder,
                        Launcher = "Xbox / Microsoft Store"
                    });
                }
                catch { }
            }
        }
        catch { }
    }

    #endregion

    #region Реестр установленных программ

    private void ScanUninstallRegistry()
    {
        string[] roots =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (string root in roots)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var uninstall = baseKey.OpenSubKey(root);
                    if (uninstall is null) continue;

                    foreach (string subName in uninstall.GetSubKeyNames())
                    {
                        try
                        {
                            using var entry = uninstall.OpenSubKey(subName);
                            if (entry is null) continue;

                            string? name = entry.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(name)) continue;

                            string? location = (entry.GetValue("InstallLocation") as string)?.Trim();
                            if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location)) continue;

                            if (!seen.Add(location)) continue;

                            long size = 0;
                            if (entry.GetValue("EstimatedSize") is int kb) size = (long)kb * 1024;
                            else if (entry.GetValue("EstimatedSize") is long kbLong) size = kbLong * 1024;

                            string? systemComponent = entry.GetValue("SystemComponent")?.ToString();
                            if (systemComponent == "1") continue;

                            _apps.Add(new InstalledApplication
                            {
                                Name = name,
                                InstallLocation = location,
                                Publisher = entry.GetValue("Publisher") as string ?? string.Empty,
                                Version = entry.GetValue("DisplayVersion") as string ?? string.Empty,
                                EstimatedSizeBytes = size,
                                IsGame = LooksLikeGame(name, location)
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }

    private static bool LooksLikeGame(string name, string path)
    {
        string normalizedPath = Paths.Normalize(path);

        foreach (string marker in LauncherFolderMarkers)
        {
            if (normalizedPath.Contains(Paths.Normalize(marker), StringComparison.Ordinal)) return true;
        }

        string haystack = name.ToLowerInvariant();
        return GameNameHints.Any(h => haystack.Contains(h));
    }

    #endregion
}

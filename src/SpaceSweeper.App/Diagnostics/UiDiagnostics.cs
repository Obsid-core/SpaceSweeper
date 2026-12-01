using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SpaceSweeper.App.Controls;
using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.Diagnostics;

/// <summary>Перехватывает ошибки привязок WPF и складывает их в журнал и файл отчёта.</summary>
public sealed class BindingErrorListener : TraceListener
{
    private readonly List<string> _messages = new();
    private readonly object _gate = new();

    public IReadOnlyList<string> Messages
    {
        get { lock (_gate) return _messages.ToArray(); }
    }

    public void Attach()
    {
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(this);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
    }

    public override void Write(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        lock (_gate) _messages.Add(message);
    }

    public override void WriteLine(string? message) => Write(message);
}

/// <summary>Программная проверка разметки: обходит дерево и находит невидимые/нулевые элементы.</summary>
public static class UiDiagnostics
{
    /// <summary>U-09: пороги WCAG 2.x (1.4.3) — обычный текст 4.5:1, крупный и неактивный 3.0:1.</summary>
    private const double MinContrastNormal = 4.5;
    private const double MinContrastLarge = 3.0;

    /// <summary>Базовый фон приложения — используется, если у элемента нет своего фона.</summary>
    private static readonly Color BgColor = Color.FromRgb(0x0F, 0x14, 0x20);

    public sealed class PageReport
    {
        public required string Page { get; init; }
        public int ElementCount { get; set; }
        public List<string> ZeroSizedVisible { get; } = new();
        public List<string> Offscreen { get; } = new();

        /// <summary>Текст того же цвета, что и фон под ним, — невидимый.</summary>
        public List<string> LowContrastText { get; } = new();

        /// <summary>L-04: текст, обрезанный без многоточия — то есть молча пропавшие символы.</summary>
        public List<string> ClippedText { get; } = new();

        public Dictionary<string, string> KeyMetrics { get; } = new();
    }

    public static string Run(MainWindow window, MainViewModel viewModel, BindingErrorListener listener)
    {
        var report = new StringBuilder();
        report.AppendLine("=== SpaceSweeper UI diagnostics ===");
        report.AppendLine($"Размер окна: {window.ActualWidth:0} x {window.ActualHeight:0}");
        report.AppendLine();

        int totalZeroSized = 0;
        int totalLowContrast = 0;
        int totalClipped = 0;

        var pages = new (string Key, string Title)[]
        {
            ("drives", "Диски"),
            ("recommended", "Рекомендуемая очистка"),
            ("advanced", "Дополнительная очистка"),
            ("settings", "Настройки"),
            ("changes", "Изменения")
        };

        foreach ((string key, string title) in pages)
        {
            PageReport pageReport;
            if (key is "settings" or "changes")
            {
                var settings = window.CreateSettingsWindow();
                settings.ShowActivated = false;
                settings.Show();
                try
                {
                    if (key == "changes") settings.SetChangesVisible(true);
                    PumpLayout(settings);
                    pageReport = Inspect(settings, title);
                }
                finally { settings.Close(); }
            }
            else
            {
                viewModel.ActivePage = key;
                PumpLayout(window);
                pageReport = Inspect(window, title);
            }

            totalZeroSized += pageReport.ZeroSizedVisible.Count;
            totalLowContrast += pageReport.LowContrastText.Count;
            totalClipped += pageReport.ClippedText.Count;
            report.AppendLine($"--- {pageReport.Page} ---");
            report.AppendLine($"Элементов в дереве: {pageReport.ElementCount}");

            foreach ((string name, string value) in pageReport.KeyMetrics)
                report.AppendLine($"  {name}: {value}");

            if (pageReport.ZeroSizedVisible.Count == 0)
                report.AppendLine("  Нулевых видимых элементов: нет");
            else
            {
                report.AppendLine($"  Нулевые видимые элементы ({pageReport.ZeroSizedVisible.Count}):");
                foreach (string item in pageReport.ZeroSizedVisible.Take(12))
                    report.AppendLine("    • " + item);
            }

            if (pageReport.LowContrastText.Count == 0)
                report.AppendLine("  Невидимого текста: нет");
            else
            {
                report.AppendLine($"  Текст низкого контраста ({pageReport.LowContrastText.Count}):");
                foreach (string item in pageReport.LowContrastText.Take(12))
                    report.AppendLine("    • " + item);
            }

            // U-09: раньше проверка смотрела только на «совсем невидимый» текст (порог 1.6:1),
            // поэтому нарушения WCAG 4.5:1 не попадали в отчёт вовсе.
            report.AppendLine($"  Итого текста низкого контраста: {pageReport.LowContrastText.Count} " +
                              $"(норма {MinContrastNormal:0.0}:1; крупный и неактивный текст — {MinContrastLarge:0.0}:1)");

            // L-04: обрезанный текст.
            if (pageReport.ClippedText.Count == 0)
                report.AppendLine("  Обрезанного без многоточия текста: нет");
            else
            {
                report.AppendLine($"  Обрезанный текст ({pageReport.ClippedText.Count}):");
                foreach (string item in pageReport.ClippedText.Take(8))
                    report.AppendLine("    • " + item);
            }

            report.AppendLine();
        }

        report.AppendLine("=== Ошибки привязок ===");
        IReadOnlyList<string> bindingMessages = listener.Messages;
        if (bindingMessages.Count == 0)
        {
            report.AppendLine("Ошибок привязок не зафиксировано.");
        }
        else
        {
            foreach (string message in bindingMessages.Take(25))
                report.AppendLine("  " + message.Trim());
        }

        // U-04, U-03, U-10: проверки, которые не требуют живых данных.
        report.Append(TreemapPaletteReport());
        report.Append(CleanupTextReport());
        report.Append(MeasurementCacheReport());

        // F-01: имена пунктов списков в дереве доступности — для скринридера.
        report.Append(AccessibilityReport(window, viewModel));

        // Проверка самих проверок: если детекторы слепые, и вердикт ничего не стоит.
        string sanity = DetectorSanityReport(window);
        report.Append(sanity);

        report.AppendLine();
        report.AppendLine("=== Итог проверки интерфейса ===");
        report.AppendLine($"  Текст низкого контраста: {totalLowContrast}");
        report.AppendLine($"  Текст обрезан без многоточия: {totalClipped}");
        report.AppendLine($"  Нулевых видимых элементов: {totalZeroSized}");
        report.AppendLine($"  Ошибок привязок: {bindingMessages.Count}");
        report.AppendLine($"  Пунктов списков без осмысленного имени (UIA): {AccessibilityProblems}");
        bool clean = totalLowContrast + totalClipped + totalZeroSized + bindingMessages.Count == 0 &&
                     AccessibilityProblems == 0 &&
                     !sanity.Contains("ПРОБЛЕМА");
        report.AppendLine("  Итог проверки интерфейса: " + (clean ? "OK" : "ПРОБЛЕМА"));

        return report.ToString();
    }

    /// <summary>
    /// Урок DEL-02: проверка обязана ловить подставной дефект. Если детектор обрезки или
    /// контраста «слепой», вердикт самопроверки ничего не стоит. Проверяем на подставных данных.
    /// </summary>
    public static string DetectorSanityReport(MainWindow window)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== Проверка самих проверок (подставные дефекты) ===");

        var probe = new TextBlock
        {
            Text = "Подставная строка для проверки детектора обрезки",
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap
        };
        TextOptions.SetTextFormattingMode(probe, TextFormattingMode.Display);
        double needed = MeasureTextWidth(probe);

        // Изобразить подставную обрезку через дерево не удаётся: WPF выдаёт поставленному
        // в Grid элементу желаемую ширину (проверено — ActualWidth 319 px при Width=20),
        // поэтому проверяем обе половины детектора по отдельности: измерение и сравнение.
        bool measured = needed > 0;
        bool clipDetected = WouldClip(needed, 20);
        report.AppendLine($"  Обрезка: измерение дало {needed:0} px для подставной строки — " +
                          $"{(measured ? "OK" : "СЛЕПОЕ (ноль)")}; сравнение «нужно {needed:0} px, есть 20 px» — " +
                          $"{(clipDetected ? "обрезку ловит" : "НЕ ловит (детектор слепой)")}");

        double badPair = ContrastRatio(Color.FromRgb(0x93, 0xA2, 0xBA), Colors.White);
        double goodPair = ContrastRatio(Color.FromRgb(0xE7, 0xEC, 0xF5), Color.FromRgb(0x0F, 0x14, 0x20));
        bool badDetected = badPair < MinContrastNormal;
        bool goodPassed = goodPair >= MinContrastNormal;
        report.AppendLine($"  Контраст: заведомо провальная пара {badPair:0.00}:1 — " +
                          $"{(badDetected ? "найдена" : "НЕ найдена (детектор слепой)")}; заведомо хорошая " +
                          $"{goodPair:0.00}:1 — {(goodPassed ? "не срабатывает" : "ЛОЖНОЕ срабатывание")}");

        bool ok = measured && clipDetected && badDetected && goodPassed;

        // F-01: детектор имён в дереве доступности обязан ловить и имя типа, и пустое имя,
        // и не считать дефектом нормальное название диска.
        bool typeNameDetected = IsBadAccessibleName("SpaceSweeper.App.ViewModels.DriveViewModel");
        bool emptyNameDetected = IsBadAccessibleName("   ");
        bool normalNameAccepted = !IsBadAccessibleName("Локальный диск (C:)");
        report.AppendLine($"  Имена в дереве доступности (F-01): имя типа — " +
                          $"{(typeNameDetected ? "ловится" : "НЕ ловится (детектор слепой)")}, пустое имя — " +
                          $"{(emptyNameDetected ? "ловится" : "НЕ ловится (детектор слепой)")}, обычное название диска — " +
                          $"{(normalNameAccepted ? "принимается" : "ЛОЖНОЕ срабатывание")}");

        ok = ok && typeNameDetected && emptyNameDetected && normalNameAccepted;

        report.AppendLine($"  Итог проверки самих проверок: {(ok ? "OK" : "ПРОБЛЕМА — детекторы недействительны")}");
        return report.ToString();
    }

    /// <summary>U-04: минимум контраста подписи по всем 11 категориям и глубинам карты.</summary>
    public static string TreemapPaletteReport()
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== U-04: подписи на карте диска (WCAG, норма 4.5:1) ===");

        double worst = double.MaxValue;
        string worstLine = string.Empty;
        int parsed = 0;
        foreach (string line in TreemapControl.PaletteChecks())
        {
            report.AppendLine("  " + line);
            // Числа печатаются в текущей культуре (запятая как разделитель), поэтому принимаем оба варианта.
            Match match = Regex.Match(line, @"минимум ([0-9]+[.,][0-9]+):1");
            if (match.Success && double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double value))
            {
                parsed++;
                if (value < worst)
                {
                    worst = value;
                    worstLine = line;
                }
            }
        }

        // Честный вердикт: если строки не разобрались, проверка не могла ничего подтвердить.
        bool pass = parsed == 11 && worst >= MinContrastNormal;
        if (parsed == 0)
        {
            report.AppendLine("  Разобрано строк палитры: 0 — проверка не удалась, вердикт вынести нельзя.");
        }
        else
        {
            report.AppendLine($"  Худший случай: {worst:0.00}:1 ({worstLine.Split(':')[0]})");
        }

        report.AppendLine($"  Итог проверки U-04: {(pass
            ? "OK — все 11 категорий не ниже 4.5:1"
            : $"ПРОБЛЕМА — разобрано строк {parsed} из 11, минимум {worst:0.00}:1")}");
        return report.ToString();
    }

    /// <summary>
    /// U-03: причины отказа движка (в том числе «Требуются права администратора») должны
    /// доходить до пользователя. Проверяем на синтетической сессии — без единого удаления.
    /// </summary>
    public static string CleanupTextReport()
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== U-03: причины отказа в отчёте очистки (синтетическая сессия, без удаления) ===");

        var session = new CleanupSession();
        var category = new CleanupReport { CategoryId = "restore-points", CategoryTitle = "Точки восстановления" };
        category.Results.Add(new CleanupResult
        {
            Path = "::restorepoints",
            Outcome = CleanupOutcome.Failed,
            Error = "Требуются права администратора"
        });
        category.Results.Add(new CleanupResult
        {
            Path = @"C:\Windows\Prefetch\layout.ini",
            Outcome = CleanupOutcome.Protected,
            Error = "Защищённый системный путь"
        });
        category.Results.Add(new CleanupResult
        {
            Path = @"C:\Temp\trash.bin",
            Outcome = CleanupOutcome.Deleted,
            DeletedCount = 1,
            FreedBytes = 1024
        });
        session.Reports.Add(category);

        string text = CleanupViewModel.BuildReport(session);
        bool header = text.Contains("Что не получилось и почему:", StringComparison.Ordinal);
        bool adminReason = text.Contains("Требуются права администратора", StringComparison.Ordinal);
        bool protectedReason = text.Contains("Защищённый системный путь", StringComparison.Ordinal);
        bool adminHint = text.Contains("Перезапустить от админа", StringComparison.Ordinal);

        report.AppendLine($"  Заголовок «Что не получилось и почему»: {(header ? "есть" : "НЕТ")}");
        report.AppendLine($"  Причина «Требуются права администратора»: {(adminReason ? "есть" : "НЕТ")}");
        report.AppendLine($"  Причина «Защищённый системный путь»: {(protectedReason ? "есть" : "НЕТ")}");
        report.AppendLine($"  Подсказка про перезапуск от админа: {(adminHint ? "есть" : "НЕТ")}");
        report.AppendLine($"  Итог проверки U-03: {(header && adminReason && protectedReason && adminHint ? "OK" : "ПРОБЛЕМА")}");
        report.AppendLine("  Текст отчёта:");
        foreach (string line in text.Split(Environment.NewLine))
            report.AppendLine("    " + line);

        return report.ToString();
    }

    /// <summary>U-10: повторный проход по тем же местам не должен измерять их заново.</summary>
    public static string MeasurementCacheReport()
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== U-10: кэш измерений (синтетическая проверка) ===");

        var cache = new CleanupMeasurementCache();
        var first = new CleanupTarget { Path = @"C:\Test\Cache", DisplayName = "Проверка" };
        bool miss = !cache.TryApply(first) && cache.Misses == 1;

        first.Size = 123456;
        first.ItemCount = 7;
        first.Exists = true;
        cache.Store(first);

        var second = new CleanupTarget { Path = @"c:\test\cache", DisplayName = "Проверка" };
        bool hit = cache.TryApply(second) && second.Size == 123456 && second.ItemCount == 7;

        report.AppendLine($"  Первый проход (промах и запись): {(miss ? "OK" : "ПРОБЛЕМА")}, промахов {cache.Misses}");
        report.AppendLine($"  Повторный проход из кэша: {(hit ? "OK" : "ПРОБЛЕМА")}, попаданий {cache.Hits}, " +
                          $"размер {second.Size}, объектов {second.ItemCount}");
        report.AppendLine($"  Возраст записи: {cache.AgeSeconds(first.Path)} с при сроке жизни " +
                          $"{CleanupMeasurementCache.LifetimeSeconds:0} с");
        report.AppendLine($"  Итог проверки U-10: {(miss && hit ? "OK" : "ПРОБЛЕМА")}");

        return report.ToString();
    }

    /// <summary>
    /// L-01/L-02: компоновка при окне 1160×700 — на экране 1366×768 рабочая область по высоте
    /// около 728 px, поэтому окно не должно требовать больше.
    /// </summary>
    public static string SmallWindowReport(MainWindow window, MainViewModel viewModel)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== L-01/L-02: компоновка при окне 1160x700 (экран 1366x768) ===");

        double width = window.Width;
        double height = window.Height;
        try
        {
            window.Width = 1160;
            window.Height = 700;
            viewModel.ActivePage = "drives";
            PumpLayout(window);

            PageReport page = Inspect(window, "Занятое место (1160x700)");
            report.AppendLine($"  Размер окна: {window.ActualWidth:0} x {window.ActualHeight:0}");
            report.AppendLine($"  Нулевых видимых элементов: {page.ZeroSizedVisible.Count}");
            foreach (string item in page.ZeroSizedVisible.Take(6))
                report.AppendLine("    • " + item);

            report.AppendLine($"  Обрезанного текста: {page.ClippedText.Count}");
            foreach (string item in page.ClippedText.Take(6))
                report.AppendLine("    • " + item);

            foreach ((string name, string value) in page.KeyMetrics)
                report.AppendLine($"  {name}: {value}");

            bool fits = window.ActualHeight <= 728.5;
            report.AppendLine($"  Итог L-01/L-02: {(fits ? "OK — окно помещается в 1366x768" : "ПРОБЛЕМА — окно выше рабочей области")}");
        }
        finally
        {
            window.Width = width;
            window.Height = height;
            PumpLayout(window);
        }

        return report.ToString();
    }

    /// <summary>Сколько раз проверка покрытия плиток нашла расхождение (F-1, t38).</summary>
    public static int TilesCoverageProblems { get; private set; }

    /// <summary>
    /// F-1 (t38): плитки категорий обязаны покрывать дерево целиком. Проверяются две вещи —
    /// сумма напечатанных плиток равна объёму корня (разница 0) и у каждой категории с ненулевым
    /// объёмом есть плитка. Одной суммы мало: при двух ошибках сразу (потеряли один размер,
    /// прибавили другой) сумма может сойтись. В отчёт печатаются измеренные числа, а не только
    /// вердикт: строку «Сумма напечатанных плиток», «root.Size» и «Разница» видно в ui-report.txt.
    /// </summary>
    public static string TilesCoverageReport(MainViewModel viewModel, string mode)
    {
        SpaceViewModel space = viewModel.Space;
        long root = space.RootTotalBytes;
        long tiles = space.TilesTotalBytes;
        long system = space.SystemTileBytes;
        long difference = root - tiles;

        double Share(long value) => root > 0 ? 100.0 * value / root : 0;

        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine($"=== F-1: покрытие диска плитками ({mode}) ===");
        report.AppendLine($"  Плиток напечатано: {space.Tiles.Count}");

        string systemTitle = "—";
        string systemColor = "—";
        foreach (CategoryTile tile in space.Tiles)
        {
            report.AppendLine($"    {tile.SizeText,12}  {tile.ShareText,7}  {tile.Title,-16} " +
                              $"полоска {tile.Color}  ({tile.Size} байт)");
            if (tile.Key == nameof(SpaceCategory.System))
            {
                systemTitle = tile.Title;
                systemColor = tile.Color;
            }
        }

        report.AppendLine($"  Сумма напечатанных плиток: {tiles} байт = {tiles / 1073741824.0:0.0} ГиБ " +
                          $"({Share(tiles):0.00} %)");
        report.AppendLine($"  root.Size: {root} байт = {root / 1073741824.0:0.0} ГиБ");
        report.AppendLine($"  Разница: {difference} байт ({Share(difference):0.00} %)");

        // Каждая категория с ненулевым объёмом обязана быть видна плиткой.
        var missing = new List<string>();
        foreach (KeyValuePair<SpaceCategory, long> pair in space.CategoryTotals)
        {
            if (pair.Value <= 0) continue;

            bool hasTile = false;
            foreach (CategoryTile tile in space.Tiles)
            {
                if (tile.Key != pair.Key.ToString()) continue;
                hasTile = true;
                break;
            }

            if (!hasTile) missing.Add($"{pair.Key} ({pair.Value} байт)");
        }

        string systemLine = system > 0
            ? $"«{systemTitle}», {system} байт ({Share(system):0.00} %), полоска {systemColor}"
            : "отсутствует";
        report.AppendLine("  Плитка системной категории: " + systemLine);
        report.AppendLine("  Категории без плитки: " + (missing.Count == 0 ? "нет" : string.Join(", ", missing)));

        // F-1 (t38, ревизия 3): подпись категории в плитке обязана совпадать с подписью той же
        // категории в списке «что занимает больше всего». Два независимых словаря имён уже
        // расходились: строка C:\Windows показывалась как «Прочее», хотя в суммах те же байты
        // учитывались как System. Теперь оба имени берутся из CategoryNames.
        var nameMismatches = new List<string>();
        int nameChecks = 0;
        foreach (CategoryTile tile in space.Tiles)
        {
            if (!Enum.TryParse(tile.Key, out SpaceCategory category)) continue;

            TopItemViewModel? sample = null;
            foreach (TopItemViewModel item in space.TopItems)
            {
                if (item.Node.Category != category) continue;
                sample = item;
                break;
            }

            if (sample is null) continue;

            nameChecks++;
            if (!string.Equals(tile.Title, sample.CategoryText, StringComparison.Ordinal))
                nameMismatches.Add($"{category}: плитка «{tile.Title}» ≠ список «{sample.CategoryText}» " +
                                   $"(строка «{sample.Name}»)");
        }

        report.AppendLine($"  Сверка имён (плитка ↔ список): сверено категорий {nameChecks}, " +
                          (nameMismatches.Count == 0
                              ? "расхождений нет"
                              : $"расхождений {nameMismatches.Count}"));
        foreach (string mismatch in nameMismatches) report.AppendLine("    " + mismatch);

        // Доказательство для отчёта: подпись самой крупной строки списка и самой крупной строки
        // системной категории. Так в отчёте видно, что C:\Windows подписан «Системное», а не «Прочее».
        if (space.TopItems.Count > 0)
            report.AppendLine($"  Крупнейшая строка списка: «{space.TopItems[0].Name}» — " +
                              $"«{space.TopItems[0].DetailText}»");

        TopItemViewModel? biggestSystem = null;
        foreach (TopItemViewModel item in space.TopItems)
        {
            if (item.Node.Category != SpaceCategory.System) continue;
            if (biggestSystem is null || item.Size > biggestSystem.Size) biggestSystem = item;
        }

        report.AppendLine("  Самая крупная строка системной категории: " + (biggestSystem is null
            ? "нет"
            : $"«{biggestSystem.Name}» — подпись «{biggestSystem.CategoryText}» ({biggestSystem.SizeText})"));

        // Чувствительность проверки: ровно эту разницу увидит дефект, если плитку системной
        // категории убрать из списка. Строка показывает, что проверка не «проходит всегда».
        report.AppendLine($"  Чувствительность: без плитки System сумма была бы на {system} байт меньше " +
                          $"({Share(system):0.00} % диска), разница стала бы {difference + system} байт");

        bool systemRequired = mode.Contains("системный", StringComparison.Ordinal);
        bool systemPresent = system > 0;

        var problems = new List<string>();
        if (difference != 0) problems.Add($"разница {difference} байт ({Share(difference):0.00} %)");
        if (missing.Count > 0) problems.Add($"категорий без плитки: {missing.Count}");
        if (nameMismatches.Count > 0) problems.Add($"расхождений имён плитка↔список: {nameMismatches.Count}");
        if (systemRequired && !systemPresent) problems.Add("в системном режиме нет плитки системной категории");

        // Приёмка F-1 п.1: подпись и полоска системной плитки берутся из тех же источников,
        // что и у остальных: имя категории и базовый цвет карты места.
        if (systemRequired && systemPresent)
        {
            string expectedTitle = CategoryNames.Of(SpaceCategory.System);
            if (!string.Equals(systemTitle, expectedTitle, StringComparison.Ordinal))
                problems.Add($"подпись системной плитки «{systemTitle}» вместо «{expectedTitle}»");
            Color fill = TreemapControl.BaseFill(SpaceCategory.System);
            string expectedColor = $"#{fill.R:X2}{fill.G:X2}{fill.B:X2}";
            if (!string.Equals(systemColor, expectedColor, StringComparison.OrdinalIgnoreCase))
                problems.Add($"полоска системной плитки {systemColor} вместо {expectedColor} из палитры карты");
        }

        bool ok = problems.Count == 0;
        if (!ok) TilesCoverageProblems++;
        report.AppendLine(ok
            ? "  Итог F-1: OK — сумма плиток равна объёму дерева, у каждой ненулевой категории есть плитка"
            : "  Итог F-1: ПРОБЛЕМА — " + string.Join("; ", problems));

        return report.ToString();
    }

    /// <summary>Проверяет результат реального сканирования, выполненного через ViewModel.</summary>
    public static string ScanningReport(MainViewModel viewModel)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== Проверка сканирования через интерфейс ===");
        report.AppendLine($"Диск: {viewModel.Space.DriveRoot}");
        report.AppendLine($"Сводка: {viewModel.Space.ScanSummary}");
        report.AppendLine($"Состояние: {viewModel.Space.StatusText}");
        report.AppendLine($"Плиток категорий: {viewModel.Space.Tiles.Count}");
        report.AppendLine($"Позиций «что занимает больше всего»: {viewModel.Space.FilteredItems.Count}");
        report.AppendLine($"Игр в списке: {viewModel.Space.Games.Count}");

        report.AppendLine();
        report.AppendLine("Категории по объёму:");
        foreach (CategoryTile tile in viewModel.Space.Tiles)
            report.AppendLine($"  {tile.SizeText,12}  {tile.ShareText,6}  {tile.Title}");

        report.AppendLine();
        report.AppendLine("Топ-10 по размеру:");
        foreach (TopItemViewModel item in viewModel.Space.FilteredItems.Take(10))
            report.AppendLine($"  {item.SizeText,12}  {item.DetailText,-22}  {item.PathText}");

        report.AppendLine();
        report.AppendLine("Игры (с реальным размером):");
        foreach (GameItemViewModel game in viewModel.Space.Games.Take(10))
            report.AppendLine($"  {game.SizeText,14}  [{game.Launcher}] {game.Name}");

        report.AppendLine();
        report.AppendLine("Карта диска:");
        TreemapControl? treemap = FindChild<TreemapControl>(viewModel.MainWindow);
        if (treemap is null) report.AppendLine("  TreemapControl не найден");
        else
        {
            report.AppendLine($"  Размер области: {treemap.ActualWidth:0}x{treemap.ActualHeight:0}");
            report.AppendLine($"  Корень: {(treemap.Root is null ? "не задан" : treemap.Root.Path)}");
            report.AppendLine($"  Нарисовано прямоугольников: {treemap.CellCount}");
            report.AppendLine($"  Подписей нарисовано: {treemap.LabelCount}");
            report.AppendLine(treemap.LabelCount == 0
                ? "  Контраст подписей: подписей нет (мелкие плитки или нет данных)"
                : $"  Худший контраст подписи: {treemap.MinLabelContrast:0.00}:1 " +
                  $"(норма {MinContrastNormal:0.0}:1)");
        }

        return report.ToString();
    }

    private static T? FindChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;

            T? deeper = FindChild<T>(child);
            if (deeper is not null) return deeper;
        }

        return null;
    }

    /// <summary>
    /// Открывает все выпадающие списки и проверяет контраст текста в них.
    /// Пункты списка живут в отдельном окне (Popup), поэтому обход начинается с PART_Popup.
    /// </summary>
    public static string DropDownReport(Window window, string pageTitle)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine($"=== Выпадающие списки ({pageTitle}) ===");

        List<ComboBox> comboBoxes = FindAll<ComboBox>(window);
        if (comboBoxes.Count == 0)
        {
            report.AppendLine("Списков не найдено.");
            return report.ToString();
        }

        int problems = 0;

        foreach (ComboBox comboBox in comboBoxes)
        {
            // Что реально видно в закрытом списке — это и есть заголовок выбранного элемента.
            comboBox.UpdateLayout();
            List<TextBlock> closedTexts = FindAll<TextBlock>(comboBox)
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .ToList();
            string closedText = closedTexts.Count == 0
                ? "(текст не отрисован)"
                : string.Join(" | ", closedTexts.Select(t => Trim(t.Text)));

            // U-08: SelectionBoxItem.ToString() у моделей даёт имя типа — это НЕ то, что видит
            // пользователь. Реальный текст берём из текстовых блоков закрытого списка.
            string selected = comboBox.SelectionBoxItem?.ToString() ?? "(пусто)";
            bool selectedIsTypeName = selected.StartsWith("SpaceSweeper.", StringComparison.Ordinal);
            comboBox.IsDropDownOpen = true;
            PumpLayout(window);

            var issues = new List<string>();
            var samples = new List<string>();
            int itemCount = 0;

            if (comboBox.Template?.FindName("PART_Popup", comboBox) is System.Windows.Controls.Primitives.Popup popup
                && popup.Child is System.Windows.FrameworkElement popupRoot)
            {
                popupRoot.UpdateLayout();
                foreach (TextBlock text in FindAll<TextBlock>(popupRoot))
                {
                    if (string.IsNullOrWhiteSpace(text.Text)) continue;
                    itemCount++;

                    Color? bg = FindBackground(text);
                    Color? fg = TryColor(text.Foreground);
                    if (bg is Color b && fg is Color f)
                    {
                        double ratio = ContrastRatio(b, f);
                        double required = text.IsEnabled ? MinContrastNormal : MinContrastLarge;
                        samples.Add($"{Trim(text.Text)}: {Hex(f)} на {Hex(b)} ({ratio:0.0}:1)");
                        if (ratio < required)
                            issues.Add($"\"{Trim(text.Text)}\": контраст {ratio:0.00} при норме {required:0.0} " +
                                       $"(текст {Hex(f)}, фон {Hex(b)})");
                    }
                }
            }
            else
            {
                issues.Add("не удалось получить содержимое списка");
            }

            comboBox.IsDropDownOpen = false;
            PumpLayout(window);

            string state = issues.Count == 0 ? "OK" : "ПРОБЛЕМА";
            report.AppendLine($"  {state}: в закрытом списке видно \"{closedText}\", " +
                              $"(ToString выбранного элемента: \"{Trim(selected)}\"" +
                              (selectedIsTypeName ? " — внутреннее значение модели, для сравнения" : "") + "), " +
                              $"пунктов с текстом {itemCount}");
            foreach (string issue in issues.Take(6))
                report.AppendLine("    • " + issue);

            foreach (string sample in samples.Take(3))
                report.AppendLine("    цвет: " + sample);

            if (closedText.Contains("ViewModels", StringComparison.Ordinal) || closedText.Contains("(текст не отрисован)"))
            {
                report.AppendLine("    • В закрытом списке отображается не название, а имя типа");
                problems++;
            }

            problems += issues.Count;
        }

        report.AppendLine($"Итого проблем с текстом в списках: {problems}");
        return report.ToString();
    }

    /// <summary>
    /// F-01: пункты списков в дереве доступности. Скринридер не видит текст шаблона — он читает имя
    /// контейнера, а WPF без AutomationProperties.Name отдаёт ToString() модели, то есть у всех дисков
    /// одинаковое «SpaceSweeper.App.ViewModels.DriveViewModel» и выбрать диск голосом невозможно.
    /// Проверка открывает каждый список, читает настоящие имена пунктов и сообщает о типовых и пустых.
    /// </summary>
    public static string AccessibilityReport(MainWindow window, MainViewModel viewModel)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== Доступность (UIA): имена пунктов списков ===");

        var problems = new List<string>();
        int checkedItems = 0;

        foreach (ComboBox comboBox in FindAll<ComboBox>(window))
        {
            string listName = AutomationProperties.GetName(comboBox);
            if (string.IsNullOrWhiteSpace(listName)) listName = "(без имени)";

            comboBox.IsDropDownOpen = true;
            PumpLayout(window);

            report.AppendLine($"  Выпадающий список «{listName}»: пунктов {comboBox.Items.Count}");
            for (int i = 0; i < comboBox.Items.Count && i < 12; i++)
            {
                string name = AccessibleNameOfItem(comboBox, i);
                checkedItems++;
                bool bad = IsBadAccessibleName(name);
                if (bad) problems.Add($"«{listName}», пункт {i + 1}: «{name}»");
                report.AppendLine($"    [{i}] «{Limit(name, 80)}»{(bad ? "   <-- имя типа или пусто" : string.Empty)}");
            }

            comboBox.IsDropDownOpen = false;
            PumpLayout(window);
        }

        // Списки остальных страниц: у категорий очистки имя задано на флажке, у пунктов — на контейнере.
        // Каждую страницу показываем и прогоняем разметку, иначе у скрытой вкладки контейнеров пунктов
        // ещё нет и проверка читала бы ToString() модели вместо имени из дерева доступности.
        // Список, встреченный на нескольких страницах, печатается один раз — там, где увиден первым.
        var seen = new HashSet<ItemsControl>();
        report.AppendLine("  Списки страниц:");
        foreach ((string page, string title) in new[]
                 {
                     ("drives", "Диски"),
                     ("recommended", "Рекомендуемая очистка"),
                     ("advanced", "Дополнительная очистка")
                 })
        {
            viewModel.ActivePage = page;
            PumpLayout(window);
            CheckLists(window, title);
        }

        void CheckLists(Window source, string title)
        {
            foreach (ItemsControl list in FindAll<ItemsControl>(source)
                         .Where(control => control is not ComboBox && control.Items.Count > 0))
            {
                if (!seen.Add(list)) continue;

                string listName = Describe(list);
                report.AppendLine($"    список «{listName}» ({title}): пунктов {list.Items.Count}");
                for (int i = 0; i < list.Items.Count && i < 12; i++)
                {
                    string itemName = AccessibleNameOfItem(list, i);
                    checkedItems++;
                    bool badItem = IsBadAccessibleName(itemName);
                    if (badItem) problems.Add($"«{title}», список «{listName}», пункт {i + 1}: «{itemName}»");
                    report.AppendLine($"      [{i}] «{Limit(itemName, 80)}»{(badItem ? "   <-- имя типа или пусто" : string.Empty)}");
                }
            }
        }

        var settings = window.CreateSettingsWindow();
        settings.ShowActivated = false;
        settings.Show();
        report.AppendLine("  Флажки (имя для скринридера):");
        int buttons = 0;
        int namelessButtons = 0;
        try
        {
            PumpLayout(settings);
            CheckLists(settings, "Настройки");
            CheckControls(window);
            CheckControls(settings);
        }
        finally { settings.Close(); }

        void CheckControls(Window source)
        {
            foreach (CheckBox box in FindAll<CheckBox>(source))
            {
                string boxName = AccessibleName(box);
                checkedItems++;
                bool badBox = IsBadAccessibleName(boxName);
                if (badBox) problems.Add($"флажок: «{boxName}»");
                report.AppendLine($"    «{Limit(boxName, 80)}»{(badBox ? "   <-- имя типа или пусто" : string.Empty)}");
            }

            foreach (Button button in FindAll<Button>(source))
            {
                buttons++;
                checkedItems++;
                string buttonName = AccessibleName(button);
                if (IsBadAccessibleName(buttonName))
                {
                    namelessButtons++;
                    problems.Add($"кнопка без имени: {button.GetType().Name}");
                }
            }
        }

        report.AppendLine($"  Кнопки: проверено {buttons}, без имени {namelessButtons}");

        AccessibilityProblems = problems.Count;
        report.AppendLine($"  Проверено пунктов списков: {checkedItems}");
        report.AppendLine($"  Пунктов с именем типа или пустым именем: {problems.Count}");
        report.AppendLine("  Итог F-01: " + (problems.Count == 0
            ? "OK — у всех пунктов списков осмысленные имена для скринридера"
            : $"ПРОБЛЕМА — {problems.Count} пунктов названы именем типа или пусты"));
        foreach (string problem in problems.Take(8))
            report.AppendLine("    • " + problem);

        return report.ToString();
    }

    /// <summary>Сколько пунктов списков в дереве доступности названы именем типа или пусты (F-01).</summary>
    public static int AccessibilityProblems { get; private set; }

    /// <summary>Имя пункта так, как его прочитает скринридер: узел дерева доступности этого пункта.</summary>
    /// <remarks>
    /// Имя берётся у детей узла доступности СПИСКА (это те самые узлы, которые отдаются наружу как
    /// пункты), а не у контейнера из ItemContainerGenerator: контейнер может оказаться презентером
    /// закрытого поля, у которого имя выводится из ToString() модели, и тогда проверка ругалась бы
    /// на имя типа там, где скринридер видит нормальное название (ложное срабатывание F-01).
    /// </remarks>
    private static string AccessibleNameOfItem(ItemsControl list, int index)
    {
        // У списка дисков контейнер пункта в закрытом состоянии — презентер поля выбора, его имя
        // выводится из ToString() модели. Достоверный источник здесь только дерево доступности.
        if (list is ComboBox)
        {
            List<string> combo = AccessibleItemNames(list);
            if (index < combo.Count)
            {
                string fromTree = combo[index].Trim();
                return fromTree.Length > 0 ? fromTree : "(пусто)";
            }
        }

        if (list.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container)
        {
            if (container is UIElement element)
            {
                string name = AccessibleName(element);
                if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
            }

            TextBlock? text = FindChild<TextBlock>(container);
            if (text is not null && !string.IsNullOrWhiteSpace(text.Text)) return text.Text.Trim();
        }

        List<string> names = AccessibleItemNames(list);
        if (index < names.Count && names[index].Trim().Length > 0) return names[index].Trim();

        if (list.Items[index] is object item && item is not null && item.ToString() is string fallback
            && !string.IsNullOrWhiteSpace(fallback))
        {
            return fallback.Trim();
        }

        return "(пусто)";
    }

    /// <summary>Имена пунктов списка из дерева доступности: дети узла этого списка.</summary>
    private static List<string> AccessibleItemNames(ItemsControl list)
    {
        var names = new List<string>();
        try
        {
            AutomationPeer? peer = UIElementAutomationPeer.CreatePeerForElement(list);
            peer ??= list switch
            {
                ComboBox combo => new ComboBoxAutomationPeer(combo),
                ListBox box => new ListBoxAutomationPeer(box),
                _ => null
            };

            if (peer is null) return names;

            List<AutomationPeer>? children = peer.GetChildren();
            if (children is null) return names;

            foreach (AutomationPeer child in children)
                names.Add(child.GetName() ?? string.Empty);
        }
        catch (Exception)
        {
            // Проверка доступности не должна ронять самопроверку.
        }

        return names;
    }

    private static string AccessibleName(UIElement element)
    {
        try
        {
            AutomationPeer? peer = UIElementAutomationPeer.CreatePeerForElement(element);
            if (peer is not null)
            {
                string name = peer.GetName();
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }
        catch (Exception)
        {
            // Проверка доступности не должна ронять самопроверку.
        }

        return AutomationProperties.GetName(element);
    }

    private static bool IsBadAccessibleName(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed == "(пусто)") return true;
        return trimmed.Contains("ViewModels.", StringComparison.Ordinal);
    }

    /// <summary>Короткое имя списка для отчёта: первый осмысленный текст внутри него.</summary>
    private static string Describe(ItemsControl list)
    {
        foreach (TextBlock text in FindAll<TextBlock>(list))
        {
            if (!string.IsNullOrWhiteSpace(text.Text)) return Trim(text.Text);
        }

        return list.Name.Length > 0 ? list.Name : list.GetType().Name;
    }

    private static string Limit(string value, int max)
    {
        if (value.Length <= max) return value;
        return value[..(max - 1)] + "…";
    }

    private static List<T> FindAll<T>(DependencyObject? root) where T : DependencyObject
    {
        var found = new List<T>();
        if (root is null) return found;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) found.Add(match);
            found.AddRange(FindAll<T>(child));
        }

        return found;
    }

    /// <summary>Публичный запуск разметки для тестов.</summary>
    public static void PumpForTest(Window window) => PumpLayout(window);

    private static void PumpLayout(Window window)
    {
        window.UpdateLayout();
        for (int i = 0; i < 5; i++)
        {
            // Важно: перегрузка Invoke(Delegate, DispatcherPriority, object) подставила бы
            // лишний аргумент делегату без параметров, поэтому приоритет передаётся первым.
            window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            window.UpdateLayout();
        }
    }

    private static PageReport Inspect(Window window, string title)
    {
        var report = new PageReport { Page = title };
        Walk(window, report, 0);

        // Ключевые метрики: находим элементы по имени типа и собираем их геометрию.
        Collect(window, window, report, "TreemapControl");
        Collect(window, window, report, "ScrollViewer");
        Collect(window, window, report, "ItemsControl");
        Collect(window, window, report, "ProgressBar");

        return report;
    }

    private static void Walk(DependencyObject root, PageReport report, int depth)
    {
        WalkCore(root, report, 0, true);
    }

    private static void WalkCore(DependencyObject root, PageReport report, int depth, bool ancestorVisible)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            bool selfVisible = child is UIElement ui ? ui.Visibility == Visibility.Visible : true;
            bool effectiveVisible = ancestorVisible && selfVisible;

            if (child is FrameworkElement element)
            {
                if (effectiveVisible) report.ElementCount++;

                // Сообщаем только о реально отображаемых элементах, у которых нет места на экране.
                if (effectiveVisible && element is TextBlock or Button or CheckBox)
                {
                    // Пустой TextBlock с нулевой шириной — это штатный placeholder, а не дефект.
                    bool isEmptyText = element is TextBlock emptyTb && string.IsNullOrWhiteSpace(emptyTb.Text);

                    bool zeroWidth = element.ActualWidth <= 0.5;
                    bool zeroHeight = element.ActualHeight <= 0.5;
                    if ((zeroWidth || zeroHeight) && !isEmptyText)
                    {
                        string label = element is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)
                            ? $" \"{Trim(tb.Text)}\""
                            : element is ContentControl cc && cc.Content is string s && !string.IsNullOrWhiteSpace(s)
                                ? $" \"{Trim(s)}\""
                                : string.Empty;

                        report.ZeroSizedVisible.Add(
                            $"{element.GetType().Name}{label} ({element.ActualWidth:0}x{element.ActualHeight:0})");
                    }
                }

                // L-04: текст без многоточия и без переноса, которому не хватило ширины.
                if (effectiveVisible && element is TextBlock clip && !string.IsNullOrWhiteSpace(clip.Text) &&
                    IsTextClipped(clip))
                {
                    report.ClippedText.Add($"\"{Trim(clip.Text)}\" нужно {MeasureTextWidth(clip):0} px, " +
                                           $"есть {clip.ActualWidth:0} px [{DescribeChain(element)}]");
                }

                // Текст, сливающийся с фоном (например, светлый на светлом), практически не виден.
                if (effectiveVisible && element is TextBlock textBlock && !string.IsNullOrWhiteSpace(textBlock.Text))
                {
                    Color? background = FindBackground(element);
                    Color? foreground = EffectiveForeground(textBlock, background);

                    if (background is Color bg && foreground is Color fg)
                    {
                        double contrast = ContrastRatio(bg, fg);
                        double required = RequiredContrast(textBlock);
                        if (contrast < required)
                        {
                            report.LowContrastText.Add(
                                $"\"{Trim(textBlock.Text)}\" контраст {contrast:0.00} при норме {required:0.0} " +
                                $"({textBlock.FontSize:0.#} px, текст {Hex(fg)}, фон {Hex(bg)}) [{DescribeChain(element)}]");
                        }
                    }
                }
            }

            WalkCore(child, report, depth + 1, effectiveVisible);
        }
    }

    /// <summary>Короткое описание цепочки предков с их фонами — для разбора ложных срабатываний.</summary>
    private static string DescribeChain(DependencyObject element)
    {
        var parts = new List<string>();
        DependencyObject? current = element;

        for (int depth = 0; current is not null && depth < 8; depth++)
        {
            Brush? brush = current switch
            {
                Border border => border.Background,
                Control control => control.Background,
                Panel panel => panel.Background,
                _ => null
            };

            string name = current.GetType().Name;
            if (brush is SolidColorBrush solid && solid.Color.A > 0)
                name += Hex(solid.Color) + (solid.Color.A >= 200 ? "" : $"a{solid.Color.A}");

            parts.Add(name);
            current = VisualTreeHelper.GetParent(current);
        }

        return string.Join(" < ", parts);
    }

    /// <summary>L-04: текст обрезан без многоточия — символы просто исчезают.</summary>
    private static bool IsTextClipped(TextBlock text)
    {
        if (text.TextTrimming != TextTrimming.None || text.TextWrapping != TextWrapping.NoWrap) return false;
        if (text.ActualWidth <= 1) return false;
        return WouldClip(MeasureTextWidth(text), text.ActualWidth);
    }

    /// <summary>L-04: нужная ширина больше доступной — значит часть строки молча пропала.</summary>
    private static bool WouldClip(double neededWidth, double availableWidth) => neededWidth > availableWidth + 0.5;

    /// <summary>
    /// L-04: ширина строки в тех же условиях, в которых её рисует приложение. Важно:
    /// TextFormattingMode=Display округляет шаги глифов до целых пикселей, поэтому
    /// FormattedText с идеальными метриками даёт завышенную ширину и ложную «обрезку».
    /// </summary>
    private static double MeasureTextWidth(TextBlock text)
    {
        var probe = new TextBlock
        {
            Text = text.Text,
            FontFamily = text.FontFamily,
            FontStyle = text.FontStyle,
            FontWeight = text.FontWeight,
            FontStretch = text.FontStretch,
            FontSize = text.FontSize,
            LineHeight = text.LineHeight,
            Padding = text.Padding,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.None
        };

        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(text));
        TextOptions.SetTextRenderingMode(probe, TextOptions.GetTextRenderingMode(text));
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static string Trim(string text)
    {
        string flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= 34 ? flat : flat.Substring(0, 33) + "…";
    }

    /// <summary>
    /// U-09: эффективный фон под элементом. Учитывает Background контролов (его рисует шаблон),
    /// полупрозрачные кисти и фон окна — раньше контролы игнорировались и на кнопках получался
    /// ложный «невидимый текст».
    /// </summary>
    private static Color? FindBackground(DependencyObject element)
    {
        var chain = new List<Color>();
        DependencyObject? current = element;
        for (int depth = 0; current is not null && depth < 60; depth++)
        {
            Brush? brush = current switch
            {
                Border border => border.Background,
                // CheckBox/RadioButton: их Background красит только квадратик галочки,
                // под подписью остаётся фон родителя — иначе получается ложное «белое».
                CheckBox or RadioButton => null,
                Control control => control.Background,
                Panel panel => panel.Background,
                _ => null
            };

            if (brush is SolidColorBrush solid && solid.Color.A > 0) chain.Add(solid.Color);
            current = VisualTreeHelper.GetParent(current);
        }

        Color result = (Application.Current?.TryFindResource("BgBrush") as SolidColorBrush)?.Color ?? BgColor;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            Color color = chain[i];
            result = Blend(color, result, color.A / 255.0);
        }

        return result;
    }

    /// <summary>U-09: какую норму применять к этому тексту (WCAG 2.x 1.4.3).</summary>
    private static double RequiredContrast(TextBlock text)
    {
        double size = text.FontSize;
        bool bold = text.FontWeight.ToOpenTypeWeight() >= 700;
        bool large = size >= 24 || (size >= 18.66 && bold);
        // Неактивные элементы из требований 1.4.3 исключены — для них проверяем хотя бы 3:1.
        return large || !text.IsEnabled ? MinContrastLarge : MinContrastNormal;
    }

    /// <summary>U-09: цвет текста с учётом унаследованной прозрачности (например, неактивная кнопка).</summary>
    private static Color? EffectiveForeground(TextBlock text, Color? background)
    {
        Color? foreground = TryColor(text.Foreground);
        if (foreground is not Color fg || background is not Color bg) return foreground;

        double opacity = 1.0;
        DependencyObject? current = text;
        for (int depth = 0; current is not null && depth < 12; depth++)
        {
            if (current is UIElement ui) opacity *= ui.Opacity;
            current = VisualTreeHelper.GetParent(current);
        }

        return opacity >= 0.999 ? fg : Blend(fg, bg, opacity);
    }

    /// <summary>Наложение цвета over на under с заданной альфой.</summary>
    private static Color Blend(Color over, Color under, double alpha)
    {
        static byte Mix(byte a, byte b, double t) => (byte)Math.Round(a * t + b * (1 - t));
        return Color.FromRgb(Mix(over.R, under.R, alpha), Mix(over.G, under.G, alpha), Mix(over.B, under.B, alpha));
    }

    private static Color? TryColor(Brush? brush) =>
        brush is SolidColorBrush solid && solid.Color.A > 40 ? solid.Color : null;

    private static string Hex(Color color) =>
        $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>Отношение контраста по WCAG (1 — текст неразличим, 21 — максимум).</summary>
    private static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double lighter = Math.Max(la, lb);
        double darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static void Collect(DependencyObject root, Window window, PageReport report, string typeName) =>
        CollectCore(root, window, report, typeName, true);

    private static void CollectCore(DependencyObject root, Window window, PageReport report, string typeName,
        bool ancestorVisible)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            bool selfVisible = child is UIElement ui ? ui.Visibility == Visibility.Visible : true;
            bool effectiveVisible = ancestorVisible && selfVisible;

            if (effectiveVisible && child is FrameworkElement element && element.GetType().Name == typeName)
            {
                string key = typeName + (string.IsNullOrEmpty(element.Name) ? "" : "#" + element.Name);
                int index = 1;
                string unique = key;
                while (report.KeyMetrics.ContainsKey(unique))
                {
                    index++;
                    unique = key + "[" + index + "]";
                }

                Point origin = element.TranslatePoint(new Point(0, 0), window);
                report.KeyMetrics[unique] =
                    $"{element.ActualWidth:0}x{element.ActualHeight:0} при ({origin.X:0},{origin.Y:0})";
            }

            CollectCore(child, window, report, typeName, effectiveVisible);
        }
    }
}

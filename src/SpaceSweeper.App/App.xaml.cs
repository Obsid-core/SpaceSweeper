using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.App;

public partial class App : Application
{
    private bool _handlingFatal;

    public AppLog Log { get; } = new();
    public AppCatalog Catalog { get; } = new();
    public Core.Services.AppSettings Settings { get; } = Core.Services.AppSettings.Load();

    /// <summary>Сторожевой таймер UI-потока (для самопроверки и диагностики зависаний).</summary>
    public Diagnostics.UiWatchdog? Watchdog { get; private set; }

    /// <summary>Приложение запущено в автоматическом режиме (самопроверка) — без диалогов.</summary>
    public bool IsAutomatedRun { get; private set; }

    internal AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    internal void ApplyTheme(AppTheme theme)
    {
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/SpaceSweeper;component/Themes/{theme}Palette.xaml", UriKind.Relative)
        };
        CurrentTheme = theme;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        IsAutomatedRun = e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase));
        AppTheme theme = Settings.Theme switch
        {
            nameof(AppTheme.Turquoise) => AppTheme.Turquoise,
            nameof(AppTheme.Light) => AppTheme.Light,
            nameof(AppTheme.Dark) => AppTheme.Dark,
            _ => Settings.UseLightTheme ? AppTheme.Light : AppTheme.Dark
        };
        if (IsAutomatedRun)
            theme = e.Args.Any(a => string.Equals(a, "--light-theme", StringComparison.OrdinalIgnoreCase))
                ? AppTheme.Light : AppTheme.Dark;
        if (theme != AppTheme.Dark) ApplyTheme(theme);

        var bindingListener = new Diagnostics.BindingErrorListener();
        bindingListener.Attach();

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("unhandled", args.Exception.ToString());

            // MessageBox прокручивает очередь сообщений и может снова вызвать разметку.
            // Поэтому показываем его один раз и не даём обработчику зациклиться.
            if (_handlingFatal)
            {
                args.Handled = true;
                return;
            }

            _handlingFatal = true;
            try
            {
                // В автоматическом режиме окно не показываем: оно заблокировало бы процесс
                // до появления человека, а нам нужен отчёт.
                if (!IsAutomatedRun)
                {
                    MessageBox.Show(
                        "Произошла непредвиденная ошибка:\n\n" + args.Exception.Message +
                        "\n\nПодробности записаны в журнал:\n" + Log.FilePath +
                        "\n\nПриложение будет закрыто.",
                        "SpaceSweeper", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                args.Handled = true;
                Shutdown(1);
            }
        };

        var main = new MainWindow();
        MainWindow = main;
        var viewModel = new MainViewModel(this) { MainWindow = main };
        main.DataContext = viewModel;
        main.Show();

        var watchdog = new Diagnostics.UiWatchdog(Dispatcher, message => Log.Write("ui-stall", message));
        watchdog.Start();
        Watchdog = watchdog;

        // Режим самопроверки разметки: --selftest [--scan-root <путь>]
        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            string? scanRoot = ReadOption(e.Args, "--scan-root");
            _ = RunSelfTestAsync(main, viewModel, bindingListener, scanRoot);
        }
    }

    /// <summary>
    /// U-03/U-10: проверяет состояния страницы очистки и работу кэша измерений на настоящих
    /// данных: первое измерение «Рекомендуемой» вкладки, переключение страниц и повторное
    /// измерение должны взять готовые числа из кэша. Ничего не удаляется.
    /// </summary>
    private async Task<string> CleanupCheckAsync(MainViewModel viewModel,
        Diagnostics.BindingErrorListener listener)
    {
        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== Состояния страницы очистки (U-01/U-03/U-10) ===");

        MainWindow window = viewModel.MainWindow!;
        viewModel.ActivePage = "recommended";
        Diagnostics.UiDiagnostics.PumpForTest(window);
        report.AppendLine($"  Подсказка про права администратора видна: {viewModel.Recommended.ShowAdminHint}");
        report.AppendLine($"  Статус до измерения: {viewModel.Recommended.StatusText}");

        bool recommendedOverlay = await MeasureWithOverlayAsync(viewModel.Recommended, cancelImmediately: false);
        report.AppendLine($"  Статус после первого измерения: {viewModel.Recommended.StatusText}");
        report.AppendLine($"  Полоса занятости после измерения: IsBusy={viewModel.Recommended.IsBusy}");
        report.AppendLine($"  Отчёт очистки: {(string.IsNullOrWhiteSpace(viewModel.Recommended.ReportText) ? "(пусто)" : "заполнен")}");

        // Переключение страниц не должно сбрасывать кэш измерений.
        viewModel.ActivePage = "advanced";
        Diagnostics.UiDiagnostics.PumpForTest(viewModel.MainWindow!);
        viewModel.ActivePage = "recommended";
        Diagnostics.UiDiagnostics.PumpForTest(viewModel.MainWindow!);

        await MeasureAsync(viewModel.Recommended);
        string second = viewModel.Recommended.StatusText;
        report.AppendLine($"  Статус после повторного измерения: {second}");

        bool cached = second.Contains("повторно не считал", StringComparison.Ordinal);
        report.AppendLine($"  Кэш U-10: {(cached ? "OK — повторный проход взял измерения из кэша" : "ПРОБЛЕМА — измерение выполнено заново")}");

        viewModel.ActivePage = "advanced";
        bool advancedOverlay = await MeasureWithOverlayAsync(viewModel.Advanced, cancelImmediately: true);
        viewModel.ActivePage = "recommended";
        report.AppendLine($"  Полоса на рекомендуемой очистке: {recommendedOverlay}");
        report.AppendLine($"  Полоса на дополнительной очистке при отмене: {advancedOverlay}");
        report.AppendLine($"  Итог анимации очистки: {(recommendedOverlay && advancedOverlay ? "OK" : "ПРОБЛЕМА")}");
        report.AppendLine($"  Ошибок привязок к этому моменту: {listener.Messages.Count}");
        return report.ToString();

        async Task<bool> MeasureWithOverlayAsync(CleanupViewModel page, bool cancelImmediately)
        {
            bool shown = false;
            page.PropertyChanged += OnMeasurementChanged;
            try { await MeasureAsync(page); }
            finally { page.PropertyChanged -= OnMeasurementChanged; }
            return shown && !window.IsAnalysisOverlayVisible &&
                   (!cancelImmediately || page.StatusText == "Анализ отменён");

            void OnMeasurementChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName != nameof(CleanupViewModel.IsMeasuring) || !page.IsMeasuring) return;
                shown = window.IsAnalysisOverlayVisible;
                if (cancelImmediately) page.CancelCommand.Execute(null);
            }
        }
    }

    private static async Task MeasureAsync(CleanupViewModel viewModel)
    {
        viewModel.MeasureCommand.Execute(null);
        var timeout = Stopwatch.StartNew();
        while (viewModel.IsBusy && timeout.Elapsed < TimeSpan.FromMinutes(2))
            await Task.Delay(200);
        await Task.Delay(250);
    }

    /// <summary>
    /// O-1: после отмены (или ошибки) очистки показанные размеры перестают быть верными, поэтому
    /// кэш измерений теперь сбрасывается. Проверка воспроизводит это на настоящих данных: меняет
    /// содержимое измеряемого места (временная папка — категория «Временные файлы программ») и
    /// показывает две вещи сразу: со свежим кэшем число не меняется (именно это и было дефектом),
    /// а после сброса кэша повторное измерение изменение видит. Файл-зонд удаляется в конце,
    /// пользовательские файлы не трогаются.
    /// </summary>
    private async Task<string> FreshnessReportAsync(MainViewModel viewModel)
    {
        static string Mb(long bytes) => $"{bytes / 1048576.0:0.0} МБ";

        var report = new StringBuilder();
        report.AppendLine();
        report.AppendLine("=== O-1: свежесть размеров после прерванной очистки ===");

        CleanupViewModel page = viewModel.Recommended;
        CleanupMeasurementCache cache = page.MeasurementCache;
        long Total() => page.Categories.Sum(c => c.TotalSize);

        long before = Total();
        report.AppendLine($"  Итог измерений до изменения содержимого: {Mb(before)}");
        report.AppendLine($"  Записей в кэше измерений: {cache.Count}");

        string probe = Path.Combine(Path.GetTempPath(),
            "spacesweeper-o1-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        const long probeBytes = 4L * 1024 * 1024;

        bool staleOk;
        bool freshOk;
        long stale = before;
        long fresh = before;
        try
        {
            File.WriteAllBytes(probe, new byte[probeBytes]);

            // 1. Кэш ещё свежий — как сразу после отмены очистки до правки: число не меняется.
            await MeasureAsync(page);
            stale = Total();
            report.AppendLine($"  Содержимое изменилось на {Mb(probeBytes)}, кэш не сброшен: {Mb(stale)} " +
                              $"(статус: {page.StatusText})");

            // 2. Ровно то, что делает ветка отмены очистки.
            page.InvalidateMeasurements();
            report.AppendLine($"  После сброса кэша (как в ветке отмены очистки) записей: {cache.Count}");

            // 3. Теперь число обязано отразить добавленный файл.
            await MeasureAsync(page);
            fresh = Total();
            report.AppendLine($"  После повторного измерения: {Mb(fresh)} (статус: {page.StatusText})");
            report.AppendLine($"  Прирост: {Mb(fresh - stale)}");
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch
            {
                // зонд мог не создаться — на вердикт это не влияет
            }

            page.InvalidateMeasurements();
        }

        staleOk = stale == before;
        freshOk = fresh > stale && fresh - before >= probeBytes / 2;
        report.AppendLine($"  Итог O-1: {(staleOk && freshOk ? "OK" : "ПРОБЛЕМА")} — со свежим кэшем число осталось " +
                          $"{Mb(stale)} ({(staleOk ? "старые размеры, как и было до правки" : "изменилось само")}), " +
                          $"после сброса кэша стало {Mb(fresh)} " +
                          $"({(freshOk ? "изменение содержимого видно" : "изменение не видно")})");
        return report.ToString();
    }

    /// <summary>
    /// F-1 (t38): печатает раздел покрытия плиток в отчёт самопроверки и дублирует измеренные
    /// числа в журнал (kind «tiles-coverage»). Один и тот же вызов используется для обоих
    /// режимов — обычного и с системными каталогами.
    /// </summary>
    private string ReportTilesCoverage(MainViewModel viewModel, string mode)
    {
        SpaceViewModel space = viewModel.Space;
        string section = Diagnostics.UiDiagnostics.TilesCoverageReport(viewModel, mode);
        Log.Write("tiles-coverage",
            $"{mode}: tiles={space.Tiles.Count} sum={space.TilesTotalBytes} root={space.RootTotalBytes} " +
            $"diff={space.RootTotalBytes - space.TilesTotalBytes} system={space.SystemTileBytes} " +
            $"problems={Diagnostics.UiDiagnostics.TilesCoverageProblems}");
        return section;
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1].Trim().Trim('"');
        }

        return null;
    }

    private async Task RunSelfTestAsync(MainWindow main, MainViewModel viewModel,
        Diagnostics.BindingErrorListener listener, string? scanRoot)
    {
        string report;
        // O-3: вердикт «ПРОВАЛ» обязан совпадать с кодом возврата, иначе проверку нельзя
        // запускать автоматически: успешный код возврата при провале — это тот же класс
        // дефекта, что ложный «УСПЕХ» при зависании интерфейса.
        bool failed = false;
        try
        {
            Log.Write("selftest-step", "начало");
            report = Diagnostics.UiDiagnostics.Run(main, viewModel, listener);
            Log.Write("selftest-step", "диагностика вкладок готова");

            // Проверяем текст в выпадающих списках на обеих вкладках со списками.
            viewModel.ActivePage = "drives";
            Diagnostics.UiDiagnostics.PumpForTest(main);
            Log.Write("selftest-step", "перед проверкой списков");
            report += Diagnostics.UiDiagnostics.DropDownReport(main, "Занятое место");
            Log.Write("selftest-step", "проверка списков готова");

            // Сквозная проверка: реальное сканирование диска через тот же код, что и у кнопки в UI.
            bool refusalOnly = false;
            bool refusalVisible = false;
            if (string.IsNullOrWhiteSpace(scanRoot))
            {
                // Проверка, которая выключила сама себя, не имеет права выглядеть успешной.
                failed = true;
                report += Environment.NewLine + "Сканирование не запускалось: путь не передан." +
                          Environment.NewLine +
                          "ПРОВАЛ: сквозная проверка интерфейса не выполнялась (нет --scan-root)" +
                          Environment.NewLine;
            }
            else if (!Directory.Exists(scanRoot))
            {
                // U-02: недоступный диск или сетевой путь обязан дать видимый отказ, а не молчать.
                Log.Write("selftest-step", "проверка отказа U-02 для " + scanRoot);
                viewModel.ActivePage = "drives";
                viewModel.Space.DriveRoot = scanRoot;
                viewModel.Space.ScanCommand.Execute(null);

                var refusalTimeout = Stopwatch.StartNew();
                while (viewModel.Space.IsBusy && refusalTimeout.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(100);
                await Task.Delay(300);

                refusalOnly = true;
                refusalVisible = viewModel.Space.HasProblem && !string.IsNullOrWhiteSpace(viewModel.Space.ProblemText);
                report += Environment.NewLine + "=== U-02: отказ на недоступном диске ===" + Environment.NewLine;
                report += $"  Путь: {scanRoot}" + Environment.NewLine;
                report += $"  Состояние в строке статуса: {viewModel.Space.StatusText}" + Environment.NewLine;
                report += $"  Заголовок на экране: {viewModel.Space.ProblemTitle}" + Environment.NewLine;
                report += $"  Текст на экране: {viewModel.Space.ProblemText}" + Environment.NewLine;
                report += $"  Итог U-02: {(refusalVisible ? "OK — отказ виден пользователю" : "ПРОБЛЕМА — отказ не показан")}" +
                          Environment.NewLine;

                // Пустой выбор: команда анализа должна быть недоступна.
                viewModel.Space.DriveRoot = string.Empty;
                bool emptyEnabled = viewModel.Space.ScanCommand.CanExecute(null);
                report += $"  Пустой выбор: команда анализа доступна = {emptyEnabled} (ожидается False)" +
                          Environment.NewLine;
            }
            else
            {
                Log.Write("selftest-step", "перед сканированием " + scanRoot);
                viewModel.ActivePage = "drives";
                viewModel.Space.DriveRoot = scanRoot;
                viewModel.Space.ScanCommand.Execute(null);

                var timeout = Stopwatch.StartNew();
                // U-01: полоса должна оставаться видимой до завершения обоих этапов.
                var liveSnapshots = new List<string>();
                bool overlayVisibleDuringScan = main.IsAnalysisOverlayVisible;
                long lastSnapshotMs = -10_000;
                while (viewModel.Space.IsBusy && timeout.Elapsed < TimeSpan.FromMinutes(3))
                {
                    overlayVisibleDuringScan &= main.IsAnalysisOverlayVisible;
                    if (liveSnapshots.Count < 3 && (viewModel.Space.IsScanning || viewModel.Space.IsMapPending) &&
                        timeout.ElapsedMilliseconds - lastSnapshotMs >= 250)
                    {
                        lastSnapshotMs = timeout.ElapsedMilliseconds;
                        string stage = viewModel.Space.IsScanning ? "обход" : "карта";
                        string snapshot =
                            $"  Через {timeout.ElapsedMilliseconds} мс ({stage}): фаза «{viewModel.Space.PhaseText}», " +
                            $"счётчики «{viewModel.Space.ProgressCountersText}», прошло {viewModel.Space.ElapsedText}, " +
                            $"полоса видна = {main.IsAnalysisOverlayVisible}, " +
                            $"анализ доступен = {viewModel.Space.ScanCommand.CanExecute(null)}, " +
                            $"отмена по Esc доступна = {viewModel.Space.CancelCommand.CanExecute(null)}";
                        string path = viewModel.Space.CurrentPath ?? string.Empty;
                        if (path.Length > 70) path = "..." + path[^67..];
                        snapshot += ", текущий путь «" + path + "»";
                        liveSnapshots.Add(snapshot);
                    }

                    await Task.Delay(50);
                }

                report += Environment.NewLine + "=== U-01: состояние экрана во время анализа ===" + Environment.NewLine;
                if (liveSnapshots.Count == 0)
                {
                    report += "  ПРОБЛЕМА — во время анализа ни одного снимка не сделано (фаза не выставлялась)." +
                              Environment.NewLine;
                }
                else
                {
                    foreach (string snapshot in liveSnapshots) report += snapshot + Environment.NewLine;
                    report += "  Снимки U-01: фаза, счётчики и доступность команд во время анализа" +
                              Environment.NewLine;
                }

                Log.Write("selftest-step", "сканирование завершено, IsScanning=" + viewModel.Space.IsScanning +
                                           ", IsMapPending=" + viewModel.Space.IsMapPending);

                await Task.Delay(600);
                bool overlayOk = liveSnapshots.Count > 0 && overlayVisibleDuringScan && !main.IsAnalysisOverlayVisible;
                report += $"  Итог U-01: {(overlayOk ? "OK — полоса видна во время анализа и скрыта после" : "ПРОБЛЕМА — неверная видимость полосы анализа")}" +
                          Environment.NewLine;
                failed |= !overlayOk;
                report += Diagnostics.UiDiagnostics.ScanningReport(viewModel);
                report += $"  Сообщение о проблеме после успешного анализа пусто: {!viewModel.Space.HasProblem}" +
                          Environment.NewLine;
                report += $"  Этап после завершения: {viewModel.Space.PhaseText}" + Environment.NewLine;
                Log.Write("selftest-step", "отчёт по сканированию готов");

                // F-1 (t38): плитки категорий обязаны покрывать дерево целиком — и в обычном режиме,
                // и в режиме с системными каталогами. Второй режим включается тем же флагом, что и
                // галочка в настройках, но без Save(): настройки пользователя прогон не меняет.
                bool originalSystemMode = Settings.IncludeSystemInMap;
                report += ReportTilesCoverage(viewModel, originalSystemMode ? "системный режим" : "обычный режим");
                Log.Write("selftest-step", "отчёт F-1 по покрытию плиток готов (первый режим)");
                Settings.IncludeSystemInMap = !originalSystemMode;
                try
                {
                    viewModel.Space.ScanCommand.Execute(null);
                    var secondScan = Stopwatch.StartNew();
                    while (viewModel.Space.IsBusy && secondScan.Elapsed < TimeSpan.FromMinutes(3))
                        await Task.Delay(50);
                    await Task.Delay(400);

                    report += ReportTilesCoverage(viewModel,
                        originalSystemMode ? "обычный режим" : "системный режим");
                    Log.Write("selftest-step", "отчёт F-1 по покрытию плиток готов (второй режим)");
                }
                finally
                {
                    // Настройка пользователя остаётся прежней, даже если второй анализ сорвался.
                    Settings.IncludeSystemInMap = originalSystemMode;
                }

                report += Diagnostics.UiDiagnostics.SmallWindowReport(main, viewModel);
                Log.Write("selftest-step", "отчёт по малому окну готов");

                report += await CleanupCheckAsync(viewModel, listener);
                Log.Write("selftest-step", "отчёт по странице очистки готов");

                report += await FreshnessReportAsync(viewModel);
                Log.Write("selftest-step", "отчёт O-1 по свежести размеров готов");

                Watchdog?.Stop();
                report += Environment.NewLine + (Watchdog?.Report() ?? "сторожевой таймер не запускался") +
                          Environment.NewLine;

                int tiles = viewModel.Space.Tiles.Count;
                int items = viewModel.Space.FilteredItems.Count;
                int bindingErrors = listener.Messages.Count;
                double maxResponse = Watchdog?.MaxResponseMs ?? 0;
                bool sluggish = maxResponse > Diagnostics.UiWatchdog.StallThresholdMs;

                string verdict = viewModel.Space.IsBusy
                    ? "ПРОВАЛ: сканирование не завершилось за отведённое время"
                    : tiles == 0 && items == 0
                        ? "ПРОВАЛ: после сканирования нет данных"
                        : bindingErrors > 0
                            ? $"ПРОВАЛ: ошибок привязок {bindingErrors}"
                            : report.Contains("Итог анимации очистки: ПРОБЛЕМА")
                                ? "ПРОВАЛ: полоса анализа некорректно отображается на странице очистки"
                            : report.Contains("Итог проверки интерфейса: ПРОБЛЕМА")
                                ? "ПРОВАЛ: самопроверка интерфейса нашла дефекты (см. раздел «Итог проверки интерфейса»)"
                                : report.Contains("Итог O-1: ПРОБЛЕМА")
                                    ? "ПРОВАЛ: после отмены очистки повторное измерение не видит изменений"
                                    : report.Contains("Итог F-1: ПРОБЛЕМА")
                                        ? "ПРОВАЛ: плитки категорий не покрывают дерево целиком (см. раздел F-1)"
                                        : sluggish
                                    ? $"ПРОВАЛ: интерфейс не отвечал {maxResponse:0} мс (порог " +
                                      $"{Diagnostics.UiWatchdog.StallThresholdMs:0} мс)"
                                    : "УСПЕХ: данные получены";
                report += Environment.NewLine + verdict + Environment.NewLine;
                if (verdict.StartsWith("ПРОВАЛ", StringComparison.Ordinal)) failed = true;
            }

            if (refusalOnly)
            {
                failed = !refusalVisible;
                report += Environment.NewLine + (refusalVisible
                    ? "УСПЕХ: отказ на недоступном диске виден пользователю"
                    : "ПРОВАЛ: отказ на недоступном диске не показан") + Environment.NewLine;
            }
        }
        catch (Exception ex)
        {
            failed = true;
            report = "Самопроверка не удалась: " + ex;
            Log.Write("selftest-error", ex.ToString());
        }

        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SpaceSweeper", "ui-report.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // O-3: код возврата печатается в самом отчёте — его видно и когда процесс запускали
            // без ожидания (WinExe) и $LASTEXITCODE получить не удалось.
            report += Environment.NewLine + $"Код возврата самопроверки: {(failed ? 1 : 0)}" + Environment.NewLine;
            File.WriteAllText(path, report);
            Log.Write("selftest", "report=" + path);
        }
        catch (Exception ex)
        {
            Log.Write("selftest-report-error", ex.ToString());
        }
        finally
        {
            // O-3: раньше здесь всегда было 0, поэтому «ПРОВАЛ» в отчёте не мешал автоматике
            // считать прогон успешным.
            Shutdown(failed ? 1 : 0);
        }
    }
}

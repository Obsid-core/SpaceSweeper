using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using SpaceSweeper.App.Themes;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.App.ViewModels;

public sealed partial class SpaceViewModel : Mvvm.ObservableObject
{
    private readonly AppCatalog _catalog;
    private readonly AppLog _log;
    private readonly AppSettings _settings;
    private DiskScanner? _scanner;
    private CancellationTokenSource? _cts;
    private SpaceNode? _root;
    private bool _isScanning;
    private bool _mapPending;
    private readonly Stopwatch _runWatch = new();

    /// <summary>t35 (U-01): прогресс показывается примерно два раза в секунду (в допуске 2–4 раза).
    /// Публикация счётчиков на каждом шаге обхода (10 раз в секунду) стоит около 110 мс на скане и
    /// столько же на показе списка — A/B-замер t31: редакция t16 без живых счётчиков даёт 1 397–1 448 мс,
    /// с ними 1 499–1 601 мс; каждое обновление стоит около 13 мс (замер t35).
    /// Счётчики, фаза и кнопка «Отмена» при этом остаются видимыми всё время анализа.</summary>
    private const int ProgressPublishMinIntervalMs = 500;

    private long _lastProgressPublishTicks;
    private int _progressTicks;
    private int _progressPublished;
    private string _phaseText = string.Empty;
    private string _problemTitle = string.Empty;
    private string _problemText = string.Empty;
    private long _elapsedMs;
    private string _statusText = "Выберите диск и запустите сканирование";
    private string _currentPath = string.Empty;
    private double _progress;
    private long _filesScanned;
    private long _foldersScanned;
    private long _bytesScanned;
    private string _selectedFilter = "Все";
    private string _scanSummary = string.Empty;
    private string _driveRoot = string.Empty;

    public SpaceViewModel(AppCatalog catalog, AppLog log, AppSettings? settings = null)
    {
        _catalog = catalog;
        _log = log;
        _settings = settings ?? new AppSettings();
        ScanCommand = new Mvvm.AsyncRelayCommand(ScanAsync, () => !IsBusy && !string.IsNullOrEmpty(DriveRoot));
        CancelCommand = new Mvvm.RelayCommand(() => _cts?.Cancel(), () => IsScanning || _mapPending);
        RefreshCatalogCommand = new Mvvm.AsyncRelayCommand(RefreshCatalogAsync);
        OpenInExplorerCommand = new Mvvm.RelayCommand(OpenInExplorer, p => p is TopItemViewModel);
        OpenMapFolderCommand = new Mvvm.RelayCommand(OpenMapFolder, CanOpenMapFolder);
        NavigateMapCommand = new Mvvm.RelayCommand(NavigateMap,
            p => p is SpaceNode node && MapPath.Contains(node) && !ReferenceEquals(MapRoot, node));
        ClearSearchCommand = new Mvvm.RelayCommand(() => SearchQuery = string.Empty);
    }

    public ObservableCollection<TopItemViewModel> TopItems { get; } = new();
    public ObservableCollection<TopItemViewModel> FilteredItems { get; } = new();
    public ObservableCollection<CategoryTile> Tiles { get; } = new();
    public ObservableCollection<GameItemViewModel> Games { get; } = new();

    /// <summary>Корень просканированного дерева — используется картой диска.</summary>
    public SpaceNode? Root => _root;

    public bool HasTopItems => FilteredItems.Count > 0;
    public bool HasGames => Games.Count > 0;

    public Mvvm.AsyncRelayCommand ScanCommand { get; }
    public Mvvm.RelayCommand CancelCommand { get; }
    public Mvvm.AsyncRelayCommand RefreshCatalogCommand { get; }
    public Mvvm.RelayCommand OpenInExplorerCommand { get; }

    public string DriveRoot
    {
        get => _driveRoot;
        set
        {
            if (SetProperty(ref _driveRoot, value)) ScanCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Проверка перед запуском: сетевые и недоступные тома пропускаем.</summary>
    public string? ValidateScanTarget()
    {
        if (string.IsNullOrWhiteSpace(DriveRoot)) return "Сначала выберите диск";

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(DriveRoot) ?? DriveRoot);
            if (drive.DriveType == DriveType.Network)
                return "Сетевые диски не сканируются: обход по сети может занять очень долго";
            if (!drive.IsReady) return "Диск не готов к чтению";
        }
        catch (Exception ex)
        {
            return "Диск недоступен: " + ex.Message;
        }

        // U-02: сам каталог тоже мог исчезнуть между выбором диска и запуском анализа
        // (вынули носитель, переименовали или удалили папку). Раньше обход несуществующего
        // каталога заканчивался «Готово: 0 Б» — то есть успешным пустым результатом вместо отказа.
        string target = Paths.Expand(DriveRoot);
        if (string.IsNullOrEmpty(target)) return "Папка недоступна: путь не распознан";
        if (!IsExistingDirectory(target)) return "Папка недоступна: путь не существует";

        return null;
    }

    /// <summary>U-02: проверка существования каталога с учётом длинных путей (свыше 260 символов).</summary>
    private static bool IsExistingDirectory(string path)
    {
        try
        {
            return Directory.Exists(Paths.ToLong(path));
        }
        catch
        {
            return false;
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!SetProperty(ref _isScanning, value)) return;
            ScanCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(IsBusy));
        }
    }

    /// <summary>U-01: второй этап (категории, доли, плитки) идёт после списка, но анализ ещё busy.</summary>
    public bool IsMapPending
    {
        get => _mapPending;
        private set
        {
            if (!SetProperty(ref _mapPending, value)) return;
            ScanCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsIdle));
        }
    }

    /// <summary>U-01: работа идёт — показываем фазу, счётчики, путь и время вместо пустого экрана.</summary>
    public bool IsBusy => IsScanning || IsMapPending;

    public bool IsIdle => !IsBusy;

    /// <summary>U-01: текущая фаза анализа человеческими словами.</summary>
    public string PhaseText
    {
        get => _phaseText;
        private set => SetProperty(ref _phaseText, value);
    }

    /// <summary>U-01: сколько прошло с начала анализа.</summary>
    public string ElapsedText => _elapsedMs > 0 ? $"{_elapsedMs / 1000.0:0.0} с" : string.Empty;

    /// <summary>U-01: файлы, папки и объём, уже просмотренные сканером.</summary>
    public string ProgressCountersText =>
        $"Файлов: {Util.Count(_filesScanned)} · папок: {Util.Count(_foldersScanned)} · просмотрено: {Util.Bytes(_bytesScanned)}";

    /// <summary>U-02: заголовок видимого сообщения о том, почему анализ не пошёл.</summary>
    public string ProblemTitle
    {
        get => _problemTitle;
        private set => SetProperty(ref _problemTitle, value);
    }

    /// <summary>U-02: раньше отказы («Сначала выберите диск», «Диск не готов к чтению»)
    /// писались в StatusText, которого на странице не было видно вовсе.</summary>
    public string ProblemText
    {
        get => _problemText;
        private set
        {
            if (!SetProperty(ref _problemText, value)) return;
            OnPropertyChanged(nameof(HasProblem));
        }
    }

    public bool HasProblem => _problemText.Length > 0;

    private void SetProblem(string title, string text)
    {
        ProblemTitle = title;
        ProblemText = text;
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CurrentPath
    {
        get => _currentPath;
        private set => SetProperty(ref _currentPath, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string FilesText => Util.Count(_filesScanned);
    public string FoldersText => Util.Count(_foldersScanned);
    public string ScannedText => Util.Bytes(_bytesScanned);
    public string ScanSummary
    {
        get => _scanSummary;
        private set => SetProperty(ref _scanSummary, value);
    }

    /// <summary>
    /// F-1 (t38): «Все» плюс имена всех категорий ровно в том порядке, в каком выводятся плитки.
    /// Имена берутся из <see cref="CategoryNames"/>, поэтому фильтр не может разойтись с плитками
    /// и со списком (раньше здесь был свой список строк, и в нём не было «Системное»
    /// и «Рабочий стол»).
    /// </summary>
    public string[] Filters { get; } = BuildFilters();

    private static string[] BuildFilters()
    {
        var names = new string[TileOrder.Length + 1];
        names[0] = "Все";
        for (int i = 0; i < TileOrder.Length; i++)
            names[i + 1] = CategoryNames.Of(TileOrder[i]);
        return names;
    }

    public string SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (!SetProperty(ref _selectedFilter, value)) return;
            RefreshResultList();
        }
    }

    public async Task RefreshCatalogAsync()
    {
        StatusText = "Читаю список установленных игр и программ…";
        await _catalog.BuildAsync();
        var analyzer = new SpaceAnalyzer(_catalog);
        analyzer.IndexCatalog();
        _analyzer = analyzer;
        LoadGamesList();
        StatusText = _root is null
            ? $"Найдено игр: {_catalog.Games.Count}, программ: {_catalog.Applications.Count}"
            : "Список игр обновлён — запустите сканирование заново, чтобы уточнить размеры";
    }

    private SpaceAnalyzer? _analyzer;

    private void LoadGamesList()
    {
        Games.Clear();
        foreach (InstalledGame game in _catalog.Games.Take(200))
        {
            Games.Add(new GameItemViewModel
            {
                Name = game.Name,
                Launcher = game.Launcher,
                Path = game.InstallPath,
                NormalizedPath = Core.Util.Paths.Normalize(game.InstallPath)
            });
        }

        OnPropertyChanged(nameof(HasGames));
    }

    /// <summary>Подставляет размеры игр, посчитанные в фоне вместе с остальным анализом.</summary>
    private void UpdateGameSizes(Dictionary<string, long> sizes)
    {
        if (_root is null || Games.Count == 0) return;

        foreach (GameItemViewModel game in Games)
        {
            game.SizeBytes = sizes.TryGetValue(game.NormalizedPath, out long size) ? size : 0;
            game.SizeKnown = true;
        }

        // Игры на других дисках остаются без размера — показываем их после найденных.
        var ordered = Games
            .OrderByDescending(g => g.SizeBytes)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        Games.Clear();
        foreach (GameItemViewModel game in ordered)
            Games.Add(game);

        OnPropertyChanged(nameof(HasGames));
    }

    private async Task ScanAsync()
    {
        if (IsScanning || _mapPending || string.IsNullOrEmpty(DriveRoot)) return;

        string? problem = ValidateScanTarget();
        if (problem is not null)
        {
            // U-02: отказ («Сначала выберите диск», «Диск не готов к чтению», сетевой диск)
            // должен быть виден на странице, а не только в невидимом StatusText.
            SetProblem("Анализ не запущен", problem);
            StatusText = problem;
            return;
        }

        IsScanning = true;
        Progress = 0;
        _root = null;
        OnPropertyChanged(nameof(Root));
        ResetResults();
        Tiles.Clear();
        ScanSummary = string.Empty;
        _filesScanned = 0;
        _foldersScanned = 0;
        _bytesScanned = 0;
        _elapsedMs = 0;
        _runWatch.Restart();
        Interlocked.Exchange(ref _lastProgressPublishTicks, 0);
        Interlocked.Exchange(ref _progressTicks, 0);
        Interlocked.Exchange(ref _progressPublished, 0);
        OnPropertyChanged(nameof(ProgressCountersText));
        OnPropertyChanged(nameof(ElapsedText));
        PhaseText = "Обход диска: считаю файлы и папки";
        ProblemTitle = string.Empty;
        ProblemText = string.Empty;
        StatusText = "Сканирую диск…";

        _cts = new CancellationTokenSource();
        _scanner = new DiskScanner();
        _scanner.ProgressChanged += OnProgress;

        // Общий таймер прогона не останавливаем до конца: по нему видны метки обоих этапов.
        var stopwatch = Stopwatch.StartNew();
        long scanT0 = Stopwatch.GetTimestamp();
        try
        {
            _root = await _scanner.ScanAsync(DriveRoot, new ScanOptions
            {
                ExcludeSystem = !_settings.IncludeSystemInMap,
                ExtraExclusions = _settings.ExcludedFolders
            }, _cts.Token);
            long scanMs = Ms(scanT0, Stopwatch.GetTimestamp());
            OnPropertyChanged(nameof(Root));

            SpaceNode root = _root;

            // Пути игр снимаем в потоке интерфейса (коллекция принадлежит ему).
            List<string> gamePaths = Games
                .Select(g => g.NormalizedPath)
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // ЭТАП 1 — список верхних элементов. Он зависит только от размеров, а их посчитал
            // обход, поэтому список можно показать сразу после обхода: категории и плитки ждать
            // не нужно. Обход и состав дерева при этом не меняются.
            Diagnostics.PhaseTracker.Set("анализ: список");
            long topT0 = Stopwatch.GetTimestamp();
            List<SpaceNode> top = await Task.Run(() => SpaceAnalyzer.TopItems(root, null, 60), _cts.Token);
            long topMs = Ms(topT0, Stopwatch.GetTimestamp());

            var uiWatch = Stopwatch.StartNew();
            PopulateTopItems(top);
            long listMs = uiWatch.ElapsedMilliseconds;

            // Ожидание для пользователя закончилось: список уже на экране.
            // Флаг IsScanning гасим, но _mapPending держит команду от повторного запуска,
            // пока досчитываются категории и плитки.
            IsMapPending = true;
            IsScanning = false;
            PhaseText = "Список готов — считаю категории, доли и плитки";
            OnPropertyChanged(nameof(ElapsedText));
            ScanCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
            StatusText = "Список готов. Считаю категории, доли и плитки...";
            long listShownMs = stopwatch.ElapsedMilliseconds;

            _log.Write("phase",
                $"этап 1: скан {scanMs} мс · топ {topMs} мс · список {listMs} мс · список показан на {listShownMs} мс · " +
                $"полная карта считается");

            // Размеры игр не зависят от категорий — считаем их параллельно со вторым этапом.
            Task<Dictionary<string, long>> sizesTask = Task.Run(() =>
                gamePaths.Count == 0
                    ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
                    : SpaceAnalyzer.CollectMatchingSizes(root, gamePaths), _cts.Token);

            // ЭТАП 2 — категории, суммы по категориям и плитки. Дерево, байты и файлы не меняются:
            // классификация только расставляет пометки категорий, поэтому состав карты прежний.
            Diagnostics.PhaseTracker.Set("анализ: каталог");
            long catalogMs = 0;
            if (_analyzer is null)
            {
                var catalogWatch = Stopwatch.StartNew();
                await _catalog.BuildAsync();
                catalogWatch.Stop();
                catalogMs = catalogWatch.ElapsedMilliseconds;
                _analyzer = new SpaceAnalyzer(_catalog);
                _analyzer.IndexCatalog();
            }

            // Тяжёлая работа — вне потока интерфейса: иначе окно перестаёт отзываться.
            SpaceAnalyzer analyzer = _analyzer;
            Diagnostics.PhaseTracker.Set("анализ: категории на диске");
            var map = await Task.Run(() =>
            {
                long t0 = Stopwatch.GetTimestamp();
                analyzer.Classify(root);
                long t1 = Stopwatch.GetTimestamp();

                // DiskScanner.ComputeFractions здесь больше не вызывается: сканирование уже
                // посчитало размеры, файлы и доли, а классификация их не меняет.
                Dictionary<SpaceCategory, long> tiles = SpaceAnalyzer.SumByCategory(root);
                long t2 = Stopwatch.GetTimestamp();

                return (Tiles: tiles, ClassifyMs: Ms(t0, t1), SumsMs: Ms(t1, t2));
            }, _cts.Token);

            Diagnostics.PhaseTracker.Set("анализ: плитки");
            var mapWatch = Stopwatch.StartNew();
            PopulateTiles(map.Tiles);
            long tilesMs = mapWatch.ElapsedMilliseconds;

            // F-1 (t38): подписи категорий у строк списка. Список построен на первом этапе, то есть
            // ДО классификации дерева, поэтому у системных папок подпись навсегда оставалась
            // «Прочее» (C:\Windows показывался как «Прочее», хотя в суммах это «Системное»).
            // Здесь строки перечитывают категорию, а фильтр пересобирается по тем же именам.
            var labelsWatch = Stopwatch.StartNew();
            RefreshTopItemCategories();
            long labelsMs = labelsWatch.ElapsedMilliseconds;

            UpdateGameSizes(await sizesTask);
            _cts.Token.ThrowIfCancellationRequested();
            long gamesMs = mapWatch.ElapsedMilliseconds;
            Diagnostics.PhaseTracker.Clear();

            // Карта и плитки перерисовываются уже с категориями.
            OnPropertyChanged(nameof(Root));
            MapPath.Add(root);
            NotifyMapChanged();

            long fullMapMs = stopwatch.ElapsedMilliseconds;
            // В сводке — время самого сканирования (как и раньше), а не всего досчёта.
            ScanSummary = $"{Util.Bytes(root.Size)} · файлов {Util.Count(root.FileCount)} · папок {Util.Count(root.FolderCount)} · за {scanMs / 1000.0:0.0} с";
            StatusText = $"Готово: {ScanSummary}";
            PhaseText = "Готово";
            OnPropertyChanged(nameof(ElapsedText));
            // t35: в ту же строку пишем, сколько тиков прогресса отдал сканер и сколько из них
            // дошло до потока интерфейса (урежение видно по числам, а не только по коду).
            _log.Write("scan",
                $"{DriveRoot} size={root.Size} files={root.FileCount} · прогресс: тиков {Volatile.Read(ref _progressTicks)}, " +
                $"публикаций {Volatile.Read(ref _progressPublished)}");

            // Фазовые времена попадают в журнал: по ним видно, где именно уходит время анализа.
            _log.Write("phase",
                $"этап 2: полная карта на {fullMapMs} мс · каталог игр {catalogMs} мс · классификация {map.ClassifyMs} мс · " +
                $"суммы {map.SumsMs} мс · плитки {tilesMs} мс · подписи списка {labelsMs} мс · игры {gamesMs} мс");
        }
        catch (OperationCanceledException)
        {
            // Отмена — не ошибка, но пользователь должен видеть, что анализ остановлен.
            StatusText = "Сканирование остановлено";
            PhaseText = "Остановлено";
        }
        catch (Exception ex)
        {
            // U-02: ошибка анализа видна прямо на странице.
            SetProblem("Анализ прерван ошибкой", "Ошибка сканирования: " + ex.Message);
            StatusText = "Ошибка сканирования: " + ex.Message;
            PhaseText = "Ошибка";
            _log.Write("scan-error", ex.ToString());
        }
        finally
        {
            if (_scanner is not null) _scanner.ProgressChanged -= OnProgress;
            _cts?.Dispose();
            _cts = null;
            _scanner = null;
            if (MapPath.Count == 0 && _root is not null)
            {
                _root = null;
                OnPropertyChanged(nameof(Root));
                ResetResults();
            }
            IsScanning = false;
            IsMapPending = false;
            _runWatch.Stop();
            ScanCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }

    private static long Ms(long from, long to) => (long)((to - from) * 1000.0 / Stopwatch.Frequency);

    private void OnProgress(ScanProgress progress)
    {
        Interlocked.Increment(ref _progressTicks);

        // t35: урежение делается здесь, до обращения к диспетчеру, поэтому лишние тики обхода
        // (сканер отдаёт их до 10 раз в секунду) не доходят до потока интерфейса вообще:
        // ни Paths.Shorten, ни счётчики, ни StatusText на них не пересчитываются.
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastProgressPublishTicks);
        if (last != 0)
        {
            if (Ms(last, now) < ProgressPublishMinIntervalMs) return;
        }
        else if (progress.FilesScanned == 0 && progress.FoldersScanned == 0)
        {
            // Первый снимок показываем уже с числами, а не «Файлов: 0 · папок: 0».
            return;
        }

        Interlocked.Exchange(ref _lastProgressPublishTicks, now);
        Interlocked.Increment(ref _progressPublished);

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _filesScanned = progress.FilesScanned;
            _foldersScanned = progress.FoldersScanned;
            _bytesScanned = progress.BytesScanned;
            CurrentPath = Paths.Shorten(progress.CurrentPath, 110);
            _elapsedMs = _runWatch.ElapsedMilliseconds;
            if (!IsMapPending) PhaseText = "Обход диска: считаю файлы и папки";
            OnPropertyChanged(nameof(ProgressCountersText));
            OnPropertyChanged(nameof(ElapsedText));
            StatusText = $"Сканирую: {Util.Count(progress.FilesScanned)} файлов, {Util.Bytes(progress.BytesScanned)}";
            // t35: FilesText/FoldersText/ScannedText не привязаны ни в одном XAML (проверено поиском),
            // поэтому в горячем пути публикации их уведомления не нужны — счётчики видны через
            // ProgressCountersText; сами свойства оставлены для совместимости.
        });
    }

    private void PopulateTopItems(List<SpaceNode> items)
    {
        var sw = Stopwatch.StartNew();
        TopItems.Clear();
        foreach (SpaceNode node in items)
            TopItems.Add(new TopItemViewModel(node));

        ApplyFilter();
        _log.Write("phase", $"список топ-{items.Count} построен за {sw.ElapsedMilliseconds} мс");
    }

    private void ApplyFilter()
    {
        FilteredItems.Clear();
        if (MapPath.Count > 1 && MapRoot is { } folder)
        {
            foreach (SpaceNode node in folder.Children
                         .Where(node => _selectedFilter == "Все" || CategoryNames.Of(node.Category) == _selectedFilter)
                         .OrderByDescending(node => node.Size).Take(FolderListLimit))
                FilteredItems.Add(new TopItemViewModel(node));
        }
        else
        {
            foreach (TopItemViewModel item in TopItems)
                if (_selectedFilter == "Все" || item.CategoryText == _selectedFilter)
                    FilteredItems.Add(item);
        }

        OnPropertyChanged(nameof(HasTopItems));
    }

    /// <summary>
    /// F-1 (t38): после классификации дерева строки списка перечитывают подпись категории,
    /// иначе они остаются с до-классификационным именем (у системных папок — «Прочее»).
    /// Фильтр пересобирается следом: он сравнивает строки по тому же имени категории.
    /// Вызывается один раз за анализ, а не по тику прогресса, — на время показа списка не влияет.
    /// </summary>
    private void RefreshTopItemCategories()
    {
        foreach (TopItemViewModel item in TopItems) item.RefreshCategory();
        ApplyFilter();
    }

    /// <summary>
    /// F-1 (t38): порядок вывода плиток. Здесь обязана быть КАЖДАЯ категория
    /// <see cref="SpaceCategory"/>: категория, забытая в списке, не показывается вовсе, и её байты
    /// просто исчезают из плиток. Так терялись системные каталоги — в режиме с системными каталогами
    /// плитки на C: покрывали 87,2 % диска, а недостающие 13,2 % были C:\Windows.
    /// </summary>
    private static readonly SpaceCategory[] TileOrder =
    {
        SpaceCategory.Games, SpaceCategory.Applications, SpaceCategory.Videos,
        SpaceCategory.Documents, SpaceCategory.Pictures, SpaceCategory.Music,
        SpaceCategory.Downloads, SpaceCategory.Desktop, SpaceCategory.Caches,
        SpaceCategory.System, SpaceCategory.Other
    };

    // Подписи плиток берутся из CategoryNames.Of() — общего источника имён (F-1, t38).
    // Свой словарь подписей был здесь вторым независимым списком имён: он разошёлся
    // с подписями строк списка, и строка C:\Windows показывалась как «Прочее».

    /// <summary>F-1 (t38): категории плиток в порядке вывода.</summary>
    public static IReadOnlyList<SpaceCategory> TileCategories => TileOrder;

    /// <summary>F-1 (t38): подпись и цвет полоски плитки для категории; false — цвета нет.</summary>
    public static bool TryDescribeTile(SpaceCategory category, out string title, out string color)
    {
        title = CategoryNames.Of(category);
        bool hasColor = CategoryPalette.TryGetColor(category, out var fill);
        color = hasColor ? $"#{fill.R:X2}{fill.G:X2}{fill.B:X2}" : string.Empty;
        return hasColor;
    }

    /// <summary>F-1 (t38): суммы по категориям из последнего анализа — для проверки покрытия.</summary>
    public IReadOnlyDictionary<SpaceCategory, long> CategoryTotals { get; private set; } =
        new Dictionary<SpaceCategory, long>();

    /// <summary>F-1 (t38): сумма размеров напечатанных плиток.</summary>
    public long TilesTotalBytes
    {
        get
        {
            long total = 0;
            foreach (CategoryTile tile in Tiles) total += tile.Size;
            return total;
        }
    }

    /// <summary>F-1 (t38): объём дерева, от которого считаются доли плиток.</summary>
    public long RootTotalBytes => _root?.Size ?? 0;

    /// <summary>F-1 (t38): размер плитки системной категории (0, если плитки нет).</summary>
    public long SystemTileBytes
    {
        get
        {
            foreach (CategoryTile tile in Tiles)
                if (tile.Key == nameof(SpaceCategory.System))
                    return tile.Size;
            return 0;
        }
    }

    private void PopulateTiles(Dictionary<SpaceCategory, long> totals)
    {
        Tiles.Clear();
        CategoryTotals = totals;
        if (_root is null) return;

        double total = Math.Max(1, _root.Size);

        foreach (SpaceCategory category in TileOrder)
        {
            long size = totals.GetValueOrDefault(category);
            if (size <= 0) continue;

            TryDescribeTile(category, out string title, out string color);
            Tiles.Add(new CategoryTile
            {
                Key = category.ToString(),
                Title = title,
                Size = size,
                SizeText = Util.Bytes(size),
                ShareText = Util.Percent(size / total),
                Color = color
            });
        }
    }

    private void OpenInExplorer(object? parameter)
    {
        if (parameter is not TopItemViewModel item) return;
        try
        {
            string path = item.Path;
            if (System.IO.File.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (System.IO.Directory.Exists(path))
                Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex)
        {
            _log.Write("explorer-error", ex.Message);
        }
    }
}

public sealed class GameItemViewModel : Mvvm.ObservableObject
{
    private long _sizeBytes;
    private bool _sizeKnown;

    public required string Name { get; init; }
    public required string Launcher { get; init; }
    public required string Path { get; init; }
    public required string NormalizedPath { get; init; }

    /// <summary>S-06: после завершённого сканирования размер либо известен, либо игра лежит
    /// на другом диске — обещать «уточнится после сканирования» уже нечего.</summary>
    public bool SizeKnown
    {
        get => _sizeKnown;
        set
        {
            if (!SetProperty(ref _sizeKnown, value)) return;
            OnPropertyChanged(nameof(SizeText));
        }
    }

    public long SizeBytes
    {
        get => _sizeBytes;
        set
        {
            if (!SetProperty(ref _sizeBytes, value)) return;
            OnPropertyChanged(nameof(SizeText));
            OnPropertyChanged(nameof(HasSize));
        }
    }

    public bool HasSize => _sizeBytes > 0;

    public string SizeText => _sizeBytes > 0
        ? Util.Bytes(_sizeBytes)
        : _sizeKnown ? "нет на диске" : "размер уточнится";

    /// <summary>Подсказка к короткому SizeText (L-04: в карточке «Игры» мало места).</summary>
    public string SizeHint => _sizeBytes > 0
        ? Util.Bytes(_sizeBytes)
        : _sizeKnown
            ? "Игра не найдена на выбранном диске — возможно, она установлена на другом"
            : "Размер станет известен после анализа диска";
}

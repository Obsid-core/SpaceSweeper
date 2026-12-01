using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.App.ViewModels;

/// <summary>ViewModel вкладки очистки: список категорий, подсчёт и запуск удаления.</summary>
public sealed class CleanupViewModel : Mvvm.ObservableObject
{
    private readonly AppLog _log;
    private readonly CleanupEngine _engine;
    private readonly CleanupMeasurer _measurer;
    private readonly AppSettings _settings;
    private readonly CleanupMeasurementCache _cache;
    private readonly HashSet<string> _uncheckedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CleanupPreviewFile> _previewFiles = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _isMeasuring;
    private bool _isCleaning;
    private string _statusText = "Нажмите «Анализировать», чтобы увидеть объём мусора";
    private string _selectedSizeText = "0 Б";
    private string _reportText = string.Empty;

    public CleanupViewModel(bool recommended, AppLog log, AppSettings? settings = null,
        CleanupMeasurementCache? cache = null)
    {
        IsRecommendedTab = recommended;
        _log = log;
        // U-10: кэш измерений общий для обеих вкладок очистки (создаётся в MainViewModel).
        _cache = cache ?? new CleanupMeasurementCache();
        _settings = settings ?? new AppSettings();
        _settings.UseRecycleBinChanged += () => OnPropertyChanged(nameof(UseRecycleBin));
        _settings.ExclusionsChanged += InvalidateMeasurements;
        _measurer = new CleanupMeasurer(_settings);
        _engine = new CleanupEngine(log, _settings);
        _engine.TargetStarted += (category, target) =>
            Application.Current?.Dispatcher.BeginInvoke(() => StatusText = $"Удаляю: {target.DisplayName}");

        Categories = new ObservableCollection<CategoryViewModel>();
        foreach (CleanupCategory category in recommended ? CleanupRules.BuildRecommended() : CleanupRules.BuildAdvanced())
            Categories.Add(new CategoryViewModel(category, this));

        MeasureCommand = new Mvvm.AsyncRelayCommand(MeasureAsync, () => !IsMeasuring && !IsCleaning);
        CancelCommand = new Mvvm.RelayCommand(() => _cts?.Cancel(), () => IsMeasuring || IsCleaning);
        CleanCommand = new Mvvm.AsyncRelayCommand(CleanAsync, () => Categories.Any(c => c.IsSelected && c.HasSelectedTargets) && !IsBusy);
        SelectAllCommand = new Mvvm.RelayCommand(_ => SetAll(true), _ => !IsMeasuring && !IsCleaning);
        SelectNoneCommand = new Mvvm.RelayCommand(_ => SetAll(false), _ => !IsMeasuring && !IsCleaning);
        ToggleExpandCommand = new Mvvm.RelayCommand(ToggleExpand);
    }

    public bool IsRecommendedTab { get; }
    public ObservableCollection<CategoryViewModel> Categories { get; }

    /// <summary>Общий кэш измерений (U-10) — используется проверками самопроверки.</summary>
    public CleanupMeasurementCache MeasurementCache => _cache;

    public Mvvm.AsyncRelayCommand MeasureCommand { get; }
    public Mvvm.RelayCommand CancelCommand { get; }
    public Mvvm.AsyncRelayCommand CleanCommand { get; }
    public Mvvm.RelayCommand SelectAllCommand { get; }
    public Mvvm.RelayCommand SelectNoneCommand { get; }
    public Mvvm.RelayCommand ToggleExpandCommand { get; }

    private void ToggleExpand(object? parameter)
    {
        if (parameter is CategoryViewModel category)
            category.IsExpanded = !category.IsExpanded;
    }

    public string HeaderText => IsRecommendedTab
        ? "Рекомендуемая очистка"
        : "Дополнительная очистка";

    public string HeaderSubtitle => IsRecommendedTab
        ? "Безопасный мусор: кэши, временные файлы, журналы. Проверено — данные и настройки не затрагиваются."
        : "Освобождает больше места, но с последствиями. Читайте описание риска перед выбором.";

    public bool IsMeasuring
    {
        get => _isMeasuring;
        private set
        {
            if (!SetProperty(ref _isMeasuring, value)) return;
            RefreshCommands();
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (!SetProperty(ref _isCleaning, value)) return;
            RefreshCommands();
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsBusy => IsMeasuring || IsCleaning;
    public bool IsIdle => !IsBusy;

    public bool UseRecycleBin
    {
        get => _settings.UseRecycleBin;
        set
        {
            if (_settings.UseRecycleBin == value) return;
            _settings.UseRecycleBin = value;
            _settings.Save();
        }
    }

    private long EstimateSelectedSize() => Categories.Where(c => c.IsSelected).Sum(c => c.SelectedSize);

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SelectedSizeText
    {
        get => _selectedSizeText;
        private set => SetProperty(ref _selectedSizeText, value);
    }

    public string ReportText
    {
        get => _reportText;
        private set => SetProperty(ref _reportText, value);
    }

    public string CleanButtonText => IsCleaning ? "Очищаю…" : $"Очистить ({SelectedSizeText})";

    /// <summary>F-03: раньше о правах администратора напоминал только блок в сайдбаре,
    /// а на страницах очистки причины отказа не объяснялись вовсе.</summary>
    public bool ShowAdminHint => !DriveService.IsRunningAsAdmin();

    public string AdminHintText =>
        "Часть мест (точки восстановления, WinSxS, гибернация) очищается только с правами администратора. " +
        "Если очистка ничего не удалила — перезапустите программу кнопкой «Перезапустить от админа».";

    public void NotifySelectionChanged()
    {
        SelectedSizeText = Format.Bytes(EstimateSelectedSize());
        OnPropertyChanged(nameof(CleanButtonText));
        CleanCommand.RaiseCanExecuteChanged();
    }

    internal bool IsFileSelected(string path) => !_uncheckedFiles.Contains(path);

    internal CleanupPreviewFile GetPreviewFile(string path, long size)
    {
        if (!_previewFiles.TryGetValue(path, out CleanupPreviewFile? file))
        {
            file = new CleanupPreviewFile(path, size, _uncheckedFiles, NotifySelectionChanged);
            _previewFiles.Add(path, file);
        }

        return file;
    }

    private void RefreshPreviews()
    {
        _previewFiles.Clear();
        foreach (CategoryViewModel category in Categories)
            category.Refresh();
        _uncheckedFiles.IntersectWith(_previewFiles.Keys);
    }

    private void SetAll(bool value)
    {
        foreach (CategoryViewModel category in Categories)
            category.IsSelected = value;
    }

    private void RefreshCommands()
    {
        MeasureCommand.RaiseCanExecuteChanged();
        CleanCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        SelectNoneCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// O-1: сбрасывает общий кэш измерений, чтобы следующее измерение считало заново.
    /// Вызывается, когда показанные числа перестали быть верными — очистка отменена или завершилась
    /// ошибкой (часть файлов могла быть уже удалена). Самопроверка вызывает этот же метод, чтобы
    /// показать: после сброса повторное измерение видит изменённое содержимое папки.
    /// </summary>
    public void InvalidateMeasurements()
    {
        _cache.Reset();
        NotifySelectionChanged();
    }

    private async Task MeasureAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _cts = cancellation;
        IsMeasuring = true;
        StatusText = "Анализирую объём мусора…";

        try
        {
            // U-10: раньше каждая вкладка измеряла свои места с нуля, и повторное измерение
            // тех же мест через секунду стоило ещё раз полный проход. Теперь уже измеренное
            // (свежее 60 с) берётся из общего кэша, измеряются только новые места.
            var pending = new List<CleanupCategory>();
            var measurements = new List<(CleanupTarget Target, CleanupTarget Measurement)>();
            int cached = 0;
            int ageSeconds = 0;
            foreach (CategoryViewModel category in Categories)
            {
                CleanupCategory clone = Clone(category.Category);
                foreach (CleanupTarget target in category.Category.Targets)
                {
                    if (_cache.TryApply(target))
                    {
                        cached++;
                        ageSeconds = Math.Max(ageSeconds, _cache.AgeSeconds(target.Path));
                        continue;
                    }

                    var measurement = new CleanupTarget
                    {
                        Path = target.Path,
                        DisplayName = target.DisplayName,
                        Kind = target.Kind,
                        Note = target.Note
                    };
                    clone.Targets.Add(measurement);
                    measurements.Add((target, measurement));
                }

                if (clone.Targets.Count > 0) pending.Add(clone);
            }

            int measured = measurements.Count;
            if (pending.Count > 0)
                await _measurer.MeasureAllAsync(pending, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            foreach (var (target, measurement) in measurements)
            {
                target.Size = measurement.Size;
                target.ItemCount = measurement.ItemCount;
                target.Exists = measurement.Exists;
                target.Note = measurement.Note;
                target.IsAccessible = measurement.IsAccessible;
                target.FilePaths = measurement.FilePaths;
                target.FileSizes = measurement.FileSizes;
                _cache.Store(target);
            }

            RefreshPreviews();

            long total = Categories.Sum(c => c.TotalSize);
            string basis = total > 0
                ? $"Найдено мусора: {Format.Bytes(total)}"
                : "Мусор не найден — кэши уже чистые";

            // Пользователь должен видеть, откуда взялись числа.
            StatusText = measured == 0 && cached > 0
                ? $"{basis} (измерено {ageSeconds} с назад — повторно не считал)"
                : basis;

            NotifySelectionChanged();
            _log.Write("measure", $"total={total};cached={cached};measured={measured}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            RefreshPreviews();
            NotifySelectionChanged();
            StatusText = "Анализ отменён";
        }
        catch (Exception ex)
        {
            StatusText = "Ошибка анализа: " + ex.Message;
            _log.Write("measure-error", ex.ToString());
        }
        finally
        {
            _cts = null;
            IsMeasuring = false;
        }
    }

    /// <summary>Копия категории с пустым списком целей — для измерения только новых мест (U-10).</summary>
    private static CleanupCategory Clone(CleanupCategory source) => new()
    {
        Id = source.Id,
        Title = source.Title,
        Description = source.Description,
        Recommended = source.Recommended,
        Risk = source.Risk
    };

    private async Task CleanAsync()
    {
        List<CategoryViewModel> selected = Categories.Where(c => c.IsSelected && c.HasSelectedTargets).ToList();
        if (selected.Count == 0) return;

        long planned = selected.Sum(c => c.SelectedSize);
        long objects = selected.Sum(c => c.SelectedItems);
        bool useRecycleBin = UseRecycleBin;
        string[] keptFiles = _uncheckedFiles.ToArray();
        List<CleanupCategory> categories = selected.Select(category =>
        {
            CleanupCategory plan = Clone(category.Category);
            plan.IsSelected = true;
            plan.Targets.AddRange(category.SelectedTargets());
            return plan;
        }).ToList();
        string names = string.Join(", ", selected.Select(c => c.Title).Take(6));
        if (selected.Count > 6) names += $" и ещё {selected.Count - 6}";

        CleanupTarget[] targets = categories.SelectMany(category => category.Targets).ToArray();
        bool containsFileCleanup = targets.Any(target => target.FilePaths.Count > 0 ||
            !target.Path.StartsWith("::", StringComparison.Ordinal));
        bool containsSystemCleanup = targets.Any(target =>
            target.Path is "::recyclebin" or "::restorepoints" or "::winsxs" or "::hibernation");

        string effects = containsFileCleanup
            ? useRecycleBin ? "Файлы будут перемещены в корзину.\n"
                : "ВНИМАНИЕ: файлы будут удалены безвозвратно.\n"
            : string.Empty;
        if (containsSystemCleanup)
            effects += "Выбранные системные операции могут привести к необратимым изменениям.\n";

        // F-02: в подтверждении видно не только количество категорий, но и что именно удаляется.
        MessageBoxResult confirmation = MessageBox.Show(
            $"Будет очищено категорий: {selected.Count}\n" +
            $"Что удаляется: {names}\n" +
            (objects > 0 ? $"Объектов в них: {Format.Count(objects)}\n" : string.Empty) +
            $"Оценка объёма: {Format.Bytes(planned)}\n\n" +
            effects + "\nПродолжить?",
            "Подтверждение очистки",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirmation != MessageBoxResult.Yes) return;

        _cts = new CancellationTokenSource();
        IsCleaning = true;
        StatusText = "Очищаю…";

        try
        {
            CleanupSession session = await _engine.ExecuteAsync(categories, new DeleteOptions
            {
                UseRecycleBin = useRecycleBin,
                KeepFiles = keptFiles
            }, _cts.Token);

            // U-03: раньше здесь были только суммарные цифры, а причины (в том числе
            // «Требуются права администратора») оставались в журнале. Теперь частичный сбой
            // и прерывание видны прямо в статусе, а подробности — в отчёте ниже.
            bool interrupted = _cts.IsCancellationRequested || session.Reports.SelectMany(r => r.Results)
                .Any(r => r.Error?.Contains("прерван", StringComparison.OrdinalIgnoreCase) == true);
            int problems = session.FailedCount + session.ProtectedCount;

            string headline;
            if (session.FreedBytes > 0)
                headline = $"Очистка завершена: освобождено {Format.Bytes(session.FreedBytes)}";
            else if (session.MovedBytes > 0)
                headline = $"Перемещено в корзину {Format.Bytes(session.MovedBytes)} — место освободится после её очистки";
            else if (problems > 0)
                headline = "Очистка не принесла места — подробности в отчёте ниже";
            else
                headline = $"Очистка завершена. Удалено объектов: {Format.Count(session.DeletedCount)}";

            if (interrupted) headline += " · очистка была прервана";
            if (problems > 0) headline += $" · проблемных объектов: {problems} (подробности ниже)";
            StatusText = headline;

            ReportText = BuildReport(session);

            // Пересчитываем цели: иначе остаются старые размеры и повторная очистка врёт.
            // U-10: после очистки числа обязательно свежие — кэш сбрасываем и наполняем заново.
            _cache.Reset();
            if (interrupted)
            {
                StatusText += " · нажмите «Анализировать», чтобы обновить размеры";
                return;
            }

            await _measurer.MeasureAllAsync(Categories.Select(c => c.Category), CancellationToken.None);

            RefreshPreviews();
            foreach (CleanupTarget target in Categories.SelectMany(category => category.Category.Targets))
                _cache.Store(target);

            NotifySelectionChanged();

            _log.Write("clean", $"freed={session.FreedBytes};deleted={session.DeletedCount};failed={session.FailedCount}");
        }
        catch (OperationCanceledException)
        {
            // O-1: часть файлов могла быть уже удалена до отмены, поэтому и числа на экране,
            // и сохранённые измерения кэша больше не описывают действительность. Раньше кэш
            // оставался жить до 60 с, и повторное «Анализировать» показывало размеры до отмены.
            InvalidateMeasurements();
            StatusText = "Очистка остановлена — размеры могли устареть, нажмите «Анализировать»";
        }
        catch (Exception ex)
        {
            InvalidateMeasurements();
            StatusText = "Ошибка очистки: " + ex.Message;
            _log.Write("clean-error", ex.ToString());
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsCleaning = false;
        }
    }

    /// <summary>
    /// Отчёт об очистке для экрана. U-03: кроме сумм перечисляет причины сбоев по местам очистки —
    /// раньше «Требуются права администратора» и «прервано» оставались только в журнале.
    /// </summary>
    internal static string BuildReport(CleanupSession session)
    {
        var lines = new List<string>
        {
            $"Итог: освобождено {Format.Bytes(session.FreedBytes)}, удалено объектов {Format.Count(session.DeletedCount)}"
        };

        if (session.MovedBytes > 0)
            lines.Add($"Перемещено в корзину: {Format.Bytes(session.MovedBytes)} (освободится после очистки корзины)");
        if (session.FailedCount > 0)
            lines.Add($"Не удалось удалить: {session.FailedCount}");
        if (session.ProtectedCount > 0)
            lines.Add($"Пропущено по защите: {session.ProtectedCount}");

        // U-03: причины по каждому месту очистки (в том числе «Требуются права администратора»
        // или «прервано») раньше оставались только в журнале. Теперь они видны на экране.
        var problems = new List<string>();
        foreach (CleanupReport report in session.Reports)
        {
            List<CleanupResult> failures = report.Results.Where(IsProblem).ToList();
            if (failures.Count == 0) continue;

            problems.Add($"• {report.CategoryTitle} — проблемных объектов: {failures.Count}");
            foreach (CleanupResult failure in failures.Take(3))
                problems.Add($"    — {ShortPath(failure.Path)}: {FailureText(failure)}");
            if (failures.Count > 3)
                problems.Add($"    — и ещё {failures.Count - 3}");
        }

        if (problems.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Что не получилось и почему:");
            lines.AddRange(problems);

            if (problems.Any(p => p.Contains("администратора", StringComparison.OrdinalIgnoreCase)))
                lines.Add("Часть мест требует прав администратора: перезапустите программу " +
                          "кнопкой «Перезапустить от админа» и повторите очистку.");
        }

        foreach (CleanupReport report in session.Reports)
        {
            if (report.FreedBytes <= 0 && report.MovedBytes <= 0 && report.DeletedCount <= 0) continue;
            string amount = report.FreedBytes > 0
                ? Format.Bytes(report.FreedBytes)
                : Format.Bytes(report.MovedBytes) + " в корзину";
            lines.Add($"• {report.CategoryTitle}: {amount}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static bool IsProblem(CleanupResult result) =>
        result.Error is not null ||
        result.Outcome is CleanupOutcome.Failed or CleanupOutcome.Protected or CleanupOutcome.Skipped;

    private static string FailureText(CleanupResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Error)) return result.Error!;
        return result.Outcome switch
        {
            CleanupOutcome.Failed => "не удалось удалить",
            CleanupOutcome.Protected => "пропущено по защите",
            CleanupOutcome.Skipped => "пропущено",
            _ => "не обработано"
        };
    }

    private static string ShortPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "(без пути)";
        return path.Length <= 80 ? path : "…" + path[^77..];
    }
}

/// <summary>Обёртка над категорией очистки для привязки к UI.</summary>
public sealed class CategoryViewModel : Mvvm.ObservableObject
{
    private readonly CleanupViewModel _owner;
    private bool _expanded;

    public CategoryViewModel(CleanupCategory category, CleanupViewModel owner)
    {
        Category = category;
        _owner = owner;
        IsSelected = false;
    }

    public CleanupCategory Category { get; }

    public string Title => Category.Title;
    public string Description => Category.Description;
    public string SizeText => Core.Util.Format.Bytes(Category.TotalSize);
    public long TotalSize => Category.TotalSize;
    public string ItemsText => Category.TotalItems > 0 ? $"{Core.Util.Format.Count(Category.TotalItems)} объектов" : string.Empty;
    public string RiskText => Category.RiskText;
    public bool IsHighRisk => Category.Risk == RiskLevel.High;
    public bool IsMediumRisk => Category.Risk == RiskLevel.Medium;
    public bool HasContent => Category.HasContent || Category.Targets.Any(t => t.Exists && t.Path == "::winsxs");
    internal bool HasSelectedTargets => SelectedItems > 0 || SelectedSize > 0 ||
        Category.Targets.Any(t => t.Exists && t.Path == "::winsxs");
    internal long SelectedSize => Category.TotalSize - Targets.Sum(t => t.UncheckedSize);
    internal long SelectedItems => Category.TotalItems - Targets.Sum(t => t.UncheckedCount);
    public bool IsRecommended => Category.Recommended;

    public ObservableCollection<TargetViewModel> Targets { get; } = new();

    public bool IsSelected
    {
        get => Category.IsSelected;
        set
        {
            if (Category.IsSelected == value) return;
            Category.IsSelected = value;
            OnPropertyChanged();
            _owner.NotifySelectionChanged();
        }
    }

    public bool IsExpanded
    {
        get => _expanded;
        set => SetProperty(ref _expanded, value);
    }

    internal IEnumerable<CleanupTarget> SelectedTargets()
    {
        foreach (CleanupTarget target in Category.Targets)
        {
            if (target.FilePaths.Count == 0)
            {
                if (!target.Path.StartsWith("::", StringComparison.Ordinal) ||
                    target.Path is "::recyclebin" or "::restorepoints" or "::winsxs" or "::hibernation")
                    yield return target;
                continue;
            }

            List<string> selected = target.FilePaths.Where(_owner.IsFileSelected).ToList();
            if (selected.Count == 0) continue;

            yield return new CleanupTarget
            {
                Path = target.Path,
                DisplayName = target.DisplayName,
                Kind = target.Kind,
                FilePaths = selected
            };
        }
    }

    public void Refresh()
    {
        Targets.Clear();
        foreach (CleanupTarget target in Category.Targets.Where(t =>
                     t.Exists && (t.Size > 0 || t.ItemCount > 0 || t.Path == "::winsxs")))
            Targets.Add(new TargetViewModel(target, _owner));

        TargetCount = Targets.Count;
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ItemsText));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(HasTargetList));
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(FirstTargetNote));
        OnPropertyChanged(nameof(HasFirstTargetNote));
    }

    public int TargetCount { get; private set; }

    public bool HasTargetList => Category.Targets.Any(t => t.FilePaths.Count > 0);

    /// <summary>
    /// U-07: XAML раньше привязывался напрямую к Targets[0].Note и при пустом списке давал
    /// 13 ошибок привязок (ArgumentOutOfRangeException) на первом открытии обеих страниц очистки.
    /// </summary>
    public string FirstTargetNote => Targets.Count > 0 ? Targets[0].Note : string.Empty;

    /// <summary>U-07: пустую строку под примечанием не показываем вовсе.</summary>
    public bool HasFirstTargetNote => Targets.Count > 0 && !string.IsNullOrEmpty(Targets[0].Note);
}

public sealed class TargetViewModel
{
    internal TargetViewModel(CleanupTarget target, CleanupViewModel owner)
    {
        Path = target.FilePaths.Count > 0 ? target.DisplayName : target.Path;
        SizeText = Format.Bytes(target.Size);
        Note = target.Note ?? string.Empty;
        Preview = target.FilePaths.Select(path => owner.GetPreviewFile(path, target.FileSizes.GetValueOrDefault(path))).ToList();
    }

    public string Path { get; }
    public string SizeText { get; }
    public string Note { get; }
    public IReadOnlyList<CleanupPreviewFile> Preview { get; }
    public bool HasPreview => Preview.Count > 0;
    internal int UncheckedCount => Preview.Count(file => !file.IsSelected);
    internal long UncheckedSize => Preview.Where(file => !file.IsSelected).Sum(file => file.Size);
}

public sealed class CleanupPreviewFile : Mvvm.ObservableObject
{
    private readonly HashSet<string> _uncheckedFiles;
    private readonly Action _selectionChanged;

    internal CleanupPreviewFile(string path, long size, HashSet<string> uncheckedFiles, Action selectionChanged)
    {
        Path = path;
        Size = size;
        _uncheckedFiles = uncheckedFiles;
        _selectionChanged = selectionChanged;
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    internal long Size { get; }
    public string SizeText => Format.Bytes(Size);

    public bool IsSelected
    {
        get => !_uncheckedFiles.Contains(Path);
        set
        {
            if (value == IsSelected) return;
            if (value) _uncheckedFiles.Remove(Path);
            else _uncheckedFiles.Add(Path);
            OnPropertyChanged();
            _selectionChanged();
        }
    }
}

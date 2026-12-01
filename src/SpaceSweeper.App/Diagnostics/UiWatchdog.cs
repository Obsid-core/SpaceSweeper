using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace SpaceSweeper.App.Diagnostics;

/// <summary>
/// Сторожевой таймер потока интерфейса: измеряет, на сколько отзывается UI.
/// Если поток заблокирован, отклик растягивается — именно это пользователь видит как «программа встала».
/// </summary>
public sealed class UiWatchdog
{
    /// <summary>Порог, после которого отклик интерфейса считается зависанием (DEL-02).</summary>
    public const double StallThresholdMs = 400;

    private readonly Dispatcher _dispatcher;
    private readonly Action<string>? _onStall;
    private readonly List<(string Phase, double StallMs)> _stalls = new();
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _running;
    private double _maxResponseMs;

    private static readonly int ProcessId = Environment.ProcessId;

    private static readonly string BuildVersion = ResolveBuildVersion();

    /// <summary>
    /// F3 ревью t16: записи о зависаниях шли без опознавательных знаков, поэтому чужой процесс (или сборка
    /// с другим порогом) портил приёмку. Теперь каждая запись подписана процессом и версией сборки.
    /// </summary>
    public static string ProcessSignature => $"pid {ProcessId}, сборка {BuildVersion}";

    private static string ResolveBuildVersion()
    {
        // Номер версии у всех сборок этой волны одинаковый (1.0.0.0), поэтому рядом печатается и время
        // создания самого файла: по этой паре запись можно привязать к конкретной сборке.
        string version = typeof(UiWatchdog).Assembly.GetName().Version?.ToString() ?? "unknown";

        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(exe);
                if (!string.IsNullOrWhiteSpace(info.FileVersion)) version = info.FileVersion!;
                return $"{version} от {File.GetLastWriteTime(exe):yyyy-MM-dd HH:mm}";
            }
        }
        catch
        {
            // версия — диагностическая подробность, из-за неё сторож падать не должен
        }

        return version;
    }

    public UiWatchdog(Dispatcher dispatcher, Action<string>? onStall = null)
    {
        _dispatcher = dispatcher;
        _onStall = onStall;
    }

    /// <summary>
    /// DEL-02: максимальный измеренный интервал без ответа интерфейса, мс.
    /// Раньше из замера вычитались 100 мс сна, а максимум вообще не запоминался — отчёт
    /// печатал «УСПЕХ» даже при зависании на 309 с.
    /// </summary>
    public double MaxResponseMs
    {
        get { lock (_gate) return _maxResponseMs; }
    }

    /// <summary>Текущая фаза работы — попадает в отчёт о зависании.</summary>
    public string Phase
    {
        get => PhaseTracker.Current;
        set => PhaseTracker.Set(value);
    }

    public void Start()
    {
        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "SpaceSweeper-Watchdog"
        };
        _thread.Start();
    }

    public void Stop() => _running = false;

    public IReadOnlyList<(string Phase, double StallMs)> Stalls
    {
        get { lock (_gate) return _stalls.ToArray(); }
    }

    private void Loop()
    {
        while (_running)
        {
            Thread.Sleep(100);

            var stopwatch = Stopwatch.StartNew();
            DispatcherOperation? operation = null;

            try
            {
                // InvokeAsync не блокирует поток UI и не требует DynamicInvoke —
                // именно на нём ломался прежний вызов через Invoke с таймаутом.
                operation = _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
                bool completed = operation.Wait(TimeSpan.FromSeconds(30)) == DispatcherOperationStatus.Completed;

                if (!completed)
                {
                    operation.Abort();
                    lock (_gate)
                    {
                        _stalls.Add((Phase + " (не ответил за 30 с)", 30_000));
                        _maxResponseMs = Math.Max(_maxResponseMs, 30_000);
                    }

                    _onStall?.Invoke($"зависание 30с в фазе: {Phase} ({ProcessSignature})");
                    continue;
                }
            }
            catch
            {
                continue;
            }

            stopwatch.Stop();
            // Честное время отклика: от постановки операции до её выполнения, без поправок.
            double response = stopwatch.Elapsed.TotalMilliseconds;

            lock (_gate) _maxResponseMs = Math.Max(_maxResponseMs, response);

            if (response > StallThresholdMs)
            {
                lock (_gate) _stalls.Add((Phase, response));
                _onStall?.Invoke($"{response:0} мс в фазе: {Phase} ({ProcessSignature})");
            }
        }
    }

    public string Report()
    {
        IReadOnlyList<(string Phase, double StallMs)> stalls = Stalls;
        double max = MaxResponseMs;
        var lines = new List<string>
        {
            stalls.Count == 0
                ? "UI: зависаний не зафиксировано"
                : $"UI: зафиксировано зависаний {stalls.Count}",
            // DEL-02: главная цифра отчёта — максимальный интервал без ответа.
            $"UI: максимальный интервал без ответа {max:0.0} мс (порог {StallThresholdMs:0} мс)"
        };

        foreach ((string phase, double stall) in stalls)
            lines.Add($"  {stall,8:0} мс  {phase}");

        // F3: отчёт подписан процессом и сборкой — по нему видно, чей это прогон, даже если рядом
        // писали в общий журнал другие экземпляры (приёмка t15 считается по своему ui-report.txt).
        lines.Add($"UI: процесс {ProcessId}, сборка {BuildVersion}");

        return string.Join(Environment.NewLine, lines);
    }
}

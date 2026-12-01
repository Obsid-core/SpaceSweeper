using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.ViewModels;

/// <summary>
/// Общий кэш измерений для вкладок «Рекомендуемая очистка» и «Дополнительная очистка» (U-10).
/// Ключ — путь места очистки, поэтому одно и то же место не измеряется дважды: раньше каждая
/// вкладка держала собственный <see cref="Core.Services.CleanupMeasurer"/> и повторное измерение
/// шло «с нуля» (в журнале это выглядело как две записи measure с одинаковым total через 1,8 с).
/// Значения живут <see cref="Lifetime"/> (60 с): пока запись свежая, и переключение вкладок, и повторное
/// нажатие «Анализировать» берут уже измеренное и заново не считают — в интерфейсе это видно как
/// «измерено N с назад — повторно не считал». Записи старше <see cref="Lifetime"/> считаются протухшими.
/// Отдельно кэш сбрасывается не по времени, а по событию: после очистки, а также после отмены или
/// ошибки очистки (O-1) — в этих случаях содержимое мест уже могло измениться, и старые числа показывать
/// нельзя.
/// </summary>
public sealed class CleanupMeasurementCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    /// <summary>Сколько живёт измерение (U-10). Публично — самопроверка печатает это число.</summary>
    public static double LifetimeSeconds => Lifetime.TotalSeconds;

    private sealed class Snapshot
    {
        public long Size;
        public long ItemCount;
        public bool Exists;
        public string? Note;
        public bool Accessible;
        public List<string> FilePaths = new();
        public Dictionary<string, long> FileSizes = new(StringComparer.OrdinalIgnoreCase);
        public DateTime MeasuredAt;
    }

    private readonly Dictionary<string, Snapshot> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сколько целей взято из кэша (для отчёта самопроверки).</summary>
    public int Hits { get; private set; }

    /// <summary>Сколько целей потребовало измерения.</summary>
    public int Misses { get; private set; }

    /// <summary>Применяет сохранённое измерение к цели. true — измерять не нужно.</summary>
    public bool TryApply(CleanupTarget target)
    {
        if (!_items.TryGetValue(Key(target), out Snapshot? snapshot) || IsStale(snapshot))
        {
            Misses++;
            return false;
        }

        target.Size = snapshot.Size;
        target.ItemCount = snapshot.ItemCount;
        target.Exists = snapshot.Exists;
        target.Note = snapshot.Note;
        target.IsAccessible = snapshot.Accessible;
        target.FilePaths = new List<string>(snapshot.FilePaths);
        target.FileSizes = new Dictionary<string, long>(snapshot.FileSizes, StringComparer.OrdinalIgnoreCase);
        Hits++;
        return true;
    }

    /// <summary>Запоминает результат измерения цели.</summary>
    public void Store(CleanupTarget target)
    {
        _items[Key(target)] = new Snapshot
        {
            Size = target.Size,
            ItemCount = target.ItemCount,
            Exists = target.Exists,
            Note = target.Note,
            Accessible = target.IsAccessible,
            FilePaths = new List<string>(target.FilePaths),
            FileSizes = new Dictionary<string, long>(target.FileSizes, StringComparer.OrdinalIgnoreCase),
            MeasuredAt = DateTime.UtcNow
        };
    }

    /// <summary>Есть ли для этого места свежее измерение (для проверок самопроверки).</summary>
    public bool Contains(string path) =>
        _items.TryGetValue(path ?? string.Empty, out Snapshot? snapshot) && !IsStale(snapshot);

    /// <summary>Сколько секунд назад сделано измерение места (для честной подписи в интерфейсе).</summary>
    public int AgeSeconds(string path)
    {
        if (!_items.TryGetValue(path ?? string.Empty, out Snapshot? snapshot)) return -1;
        return (int)Math.Max(0, (DateTime.UtcNow - snapshot.MeasuredAt).TotalSeconds);
    }

    public int Count => _items.Count;

    public void Reset()
    {
        _items.Clear();
        Hits = 0;
        Misses = 0;
    }

    private static bool IsStale(Snapshot snapshot) => DateTime.UtcNow - snapshot.MeasuredAt > Lifetime;

    private static string Key(CleanupTarget target) => target.Path ?? string.Empty;
}

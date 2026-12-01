namespace SpaceSweeper.Core.Models;

public enum RiskLevel
{
    None,
    Low,
    Medium,
    High
}

public enum CleanupKind
{
    Files,
    Directories,
    RecycleBin,
    Internal
}

/// <summary>Один экземпляр места очистки, найденный на диске.</summary>
public sealed class CleanupTarget
{
    public required string Path { get; init; }
    public required string DisplayName { get; init; }
    public CleanupKind Kind { get; init; } = CleanupKind.Files;
    public long Size { get; set; }
    public long ItemCount { get; set; }
    public bool Exists { get; set; }
    public string? Note { get; set; }
    public bool IsAccessible { get; set; } = true;

    /// <summary>
    /// Конкретные файлы, найденные измерением (старые загрузки, большие файлы, дубликаты).
    /// Если список не пуст, удаляются именно они, а не всё содержимое папки.
    /// </summary>
    public List<string> FilePaths { get; set; } = new();

    public Dictionary<string, long> FileSizes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сколько элементов показать пользователю в предпросмотре.</summary>
    public int PreviewCount => FilePaths.Count;
}

/// <summary>Правило очистки: одна категория мусора с набором путей.</summary>
public sealed class CleanupCategory
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required bool Recommended { get; init; }
    public RiskLevel Risk { get; init; } = RiskLevel.Low;

    public List<CleanupTarget> Targets { get; } = new();

    public bool IsSelected { get; set; }
    public long TotalSize => Targets.Sum(t => t.Size);
    public long TotalItems => Targets.Sum(t => t.ItemCount);
    public bool HasContent => Targets.Any(t => t.Size > 0 || t.ItemCount > 0);

    public string TotalSizeText => Util.Format.Bytes(TotalSize);

    public string RiskText => Risk switch
    {
        RiskLevel.None => "Безопасно",
        RiskLevel.Low => "Низкий риск",
        RiskLevel.Medium => "Средний риск",
        RiskLevel.High => "Высокий риск",
        _ => string.Empty
    };
}

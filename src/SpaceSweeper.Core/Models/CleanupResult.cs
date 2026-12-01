namespace SpaceSweeper.Core.Models;

public enum CleanupOutcome
{
    Deleted,
    MovedToRecycleBin,
    Skipped,
    Failed,
    Protected
}

/// <summary>Результат операции удаления по одному пути.</summary>
public sealed class CleanupResult
{
    public required string Path { get; init; }
    public CleanupOutcome Outcome { get; init; }

    /// <summary>Освобождено на диске прямо сейчас.</summary>
    public long FreedBytes { get; init; }

    /// <summary>Перемещено в корзину: место освободится только после её очистки.</summary>
    public long MovedBytes { get; init; }

    public long DeletedCount { get; init; }
    public int ProtectedItems { get; init; }
    public string? Error { get; init; }
}

public sealed class CleanupReport
{
    public required string CategoryId { get; init; }
    public required string CategoryTitle { get; init; }
    public List<CleanupResult> Results { get; } = new();

    public long FreedBytes => Results.Where(r => IsSuccess(r.Outcome)).Sum(r => r.FreedBytes);
    public long MovedBytes => Results.Where(r => IsSuccess(r.Outcome)).Sum(r => r.MovedBytes);
    public long DeletedCount => Results.Where(r => IsSuccess(r.Outcome)).Sum(r => r.DeletedCount);
    public int FailedCount => Results.Count(r => r.Outcome is CleanupOutcome.Failed or CleanupOutcome.Skipped);
    public int ProtectedCount => Results.Sum(r => r.Outcome == CleanupOutcome.Protected ? Math.Max(1, r.ProtectedItems) : r.ProtectedItems);

    public static bool IsSuccess(CleanupOutcome outcome) =>
        outcome is CleanupOutcome.Deleted or CleanupOutcome.MovedToRecycleBin;
}

/// <summary>Общий итог прогона очистки по нескольким категориям.</summary>
public sealed class CleanupSession
{
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public DateTime FinishedUtc { get; set; }
    public List<CleanupReport> Reports { get; } = new();
    public long FreedBytes => Reports.Sum(r => r.FreedBytes);
    public long MovedBytes => Reports.Sum(r => r.MovedBytes);
    public long DeletedCount => Reports.Sum(r => r.DeletedCount);
    public int FailedCount => Reports.Sum(r => r.FailedCount);
    public int ProtectedCount => Reports.Sum(r => r.ProtectedCount);
}

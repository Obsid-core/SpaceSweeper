namespace SpaceSweeper.Core.Models;

/// <summary>Категория, к которой относится крупный потребитель места.</summary>
public enum SpaceCategory
{
    Games,
    Applications,
    Documents,
    Pictures,
    Music,
    Videos,
    Downloads,
    Desktop,
    Caches,
    System,
    Other
}

/// <summary>Узел дерева занятого места (папка или файл).</summary>
public sealed class SpaceNode
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public long Size { get; set; }
    public long FileCount { get; set; }
    public long FolderCount { get; set; }
    public long LastWriteUtc { get; set; }
    public SpaceCategory Category { get; set; } = SpaceCategory.Other;
    public string? Owner { get; set; }
    public string? ProductName { get; set; }
    public List<SpaceNode> Children { get; } = new();

    public int Depth { get; set; }
    public double SizeFraction { get; set; }

    public string SizeText => Util.Format.Bytes(Size);
}

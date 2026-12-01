namespace SpaceSweeper.Core.Models;

/// <summary>Тип носителя, определённый эвристически.</summary>
public enum DriveMediaKind
{
    Unknown,
    Ssd,
    Hdd,
    Removable,
    Network,
    Optical
}

/// <summary>Один используемый диск/том.</summary>
public sealed class DriveVolume
{
    public required string Root { get; init; }
    public string Letter => Root.TrimEnd('\\');
    public string Label { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedFraction => TotalBytes <= 0 ? 0 : (double)UsedBytes / TotalBytes;
    public DriveMediaKind Media { get; set; } = DriveMediaKind.Unknown;
    public bool IsSystem { get; set; }
    public bool IsReady { get; set; }

    public string MediaName => Media switch
    {
        DriveMediaKind.Ssd => "SSD",
        DriveMediaKind.Hdd => "HDD",
        DriveMediaKind.Removable => "Съёмный",
        DriveMediaKind.Network => "Сетевой",
        DriveMediaKind.Optical => "Оптический",
        _ => "Неизвестно"
    };

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Label) ? $"Локальный диск ({Letter})" : $"{Label} ({Letter})";
}

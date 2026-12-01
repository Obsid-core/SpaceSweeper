using System.Collections.ObjectModel;
using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.App.ViewModels;

public sealed class DrivesViewModel : Mvvm.ObservableObject
{
    private DriveViewModel? _selected;
    private string _statusText = string.Empty;

    public ObservableCollection<DriveViewModel> Drives { get; } = new();

    public DriveViewModel? SelectedDrive
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public void Refresh()
    {
        Drives.Clear();
        IReadOnlyList<DriveVolume> volumes = DriveService.EnumerateVolumes();
        foreach (DriveVolume volume in volumes)
            Drives.Add(new DriveViewModel(volume));

        long total = volumes.Sum(v => v.TotalBytes);
        long free = volumes.Sum(v => v.FreeBytes);
        StatusText = volumes.Count == 0
            ? "Диски не найдены"
            : $"Дисков: {volumes.Count} · всего {Util.Bytes(total)} · свободно {Util.Bytes(free)}";
    }
}

public sealed class DriveViewModel : Mvvm.ObservableObject
{
    private readonly DriveVolume _volume;

    public DriveViewModel(DriveVolume volume) => _volume = volume;

    public string Letter => _volume.Letter;
    public string DisplayName => _volume.DisplayName;
    public string Label => string.IsNullOrWhiteSpace(_volume.Label) ? "Без метки" : _volume.Label;
    public string FileSystem => string.IsNullOrWhiteSpace(_volume.FileSystem) ? "—" : _volume.FileSystem;
    public string MediaName => _volume.MediaName;
    public bool IsSystem => _volume.IsSystem;
    public bool IsReady => _volume.IsReady;

    public string TotalText => Util.Bytes(_volume.TotalBytes);
    public string FreeText => Util.Bytes(_volume.FreeBytes);
    public string UsedText => Util.Bytes(_volume.UsedBytes);
    public string UsedPercentText => Util.Percent(_volume.UsedFraction);

    public double UsedPercentValue => Math.Round(_volume.UsedFraction * 100, 1);

    public string OccupancyText => $"{UsedText} из {TotalText}";
    public string FreeHint => $"Свободно {FreeText}";

    public bool IsLowSpace => _volume.UsedFraction >= 0.9;
    public bool IsMidSpace => _volume.UsedFraction is >= 0.75 and < 0.9;
    public bool IsHealthy => _volume.UsedFraction < 0.75;

    public string Root => _volume.Root;
    public string SystemBadge => IsSystem ? "системный" : string.Empty;
}

public static class Util
{
    public static string Bytes(long bytes) => Core.Util.Format.Bytes(bytes);
    public static string Percent(double fraction) => Core.Util.Format.Percent(fraction);
    public static string Count(long count) => Core.Util.Format.Count(count);
}

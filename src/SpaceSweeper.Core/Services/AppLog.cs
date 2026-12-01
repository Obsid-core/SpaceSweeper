using System.Text;
using System.Text.Json;

namespace SpaceSweeper.Core.Services;

/// <summary>Простой журнал операций приложения в формате JSON Lines.</summary>
public sealed class AppLog
{
    private readonly object _gate = new();
    private readonly string _filePath;

    public AppLog()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SpaceSweeper");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "operations.jsonl");
    }

    public string FilePath => _filePath;

    public void Write(string kind, string message)
    {
        try
        {
            var record = new
            {
                time = DateTime.UtcNow.ToString("O"),
                kind,
                message
            };
            string line = JsonSerializer.Serialize(record);

            lock (_gate)
            {
                File.AppendAllText(_filePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Журнал не должен ломать основную работу.
        }
    }

    public IReadOnlyList<string> Tail(int count)
    {
        try
        {
            if (!File.Exists(_filePath)) return Array.Empty<string>();
            var lines = File.ReadAllLines(_filePath);
            return lines.Length <= count ? lines : lines.Skip(lines.Length - count).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}

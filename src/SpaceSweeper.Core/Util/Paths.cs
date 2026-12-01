using System.Text;

namespace SpaceSweeper.Core.Util;

/// <summary>Работа с путями: раскрытие переменных среды, длинные пути, сравнение.</summary>
public static class Paths
{
    private const string LongPrefix = @"\\?\";

    /// <summary>Раскрывает переменные среды (%TEMP%, %LOCALAPPDATA%) и снимает кавычки.</summary>
    public static string Expand(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string expanded;
        try { expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')); }
        catch { return string.Empty; }

        // Если переменная не раскрылась — путь бесполезен.
        if (expanded.Contains('%')) return string.Empty;
        return expanded;
    }

    /// <summary>Добавляет префикс длинного пути, когда он нужен.</summary>
    public static string ToLong(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(LongPrefix, StringComparison.Ordinal)) return path;
        if (path.Length < 240) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path.Substring(2)
            : LongPrefix + path;
    }

    public static string Combine(string a, string b)
    {
        try { return Path.Combine(a, b); }
        catch { return a.TrimEnd('\\') + "\\" + b; }
    }

    public static string TrimTrailingSlash(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        if (path.Length <= 3) return path;
        return path.TrimEnd('\\', '/');
    }

    /// <summary>Нормализованный путь в нижнем регистре для сравнений.</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        // Быстрый путь: раскрытие переменных среды не нужно, если их в строке нет.
        // Этот метод вызывается миллионы раз при построении списков, поэтому экономия важна.
        string source = path;
        if (source.IndexOf('%') >= 0)
        {
            source = Expand(path);
            if (source.Length == 0) return string.Empty;
        }

        source = TrimTrailingSlash(source.Trim('"'));
        if (source.Length == 0) return string.Empty;

        return source.IndexOf('/') >= 0
            ? source.Replace('/', '\\').ToLowerInvariant()
            : source.ToLowerInvariant();
    }

    internal static string WithoutLongPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(LongPrefix, StringComparison.Ordinal) ? path[4..] : path;
    }

    internal static string NormalizeForCleanup(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Normalize(Path.GetFullPath(WithoutLongPrefix(path))); }
        catch (ArgumentException) { return string.Empty; }
        catch (NotSupportedException) { return string.Empty; }
        catch (IOException) { return string.Empty; }
    }

    /// <summary>Сравнение уже нормализованных путей: путь лежит внутри папки или равен ей.</summary>
    public static bool IsUnderNormalized(string normalizedPath, string normalizedParent)
    {
        if (normalizedPath.Length == 0 || normalizedParent.Length == 0) return false;
        if (normalizedPath.Length == normalizedParent.Length)
            return string.Equals(normalizedPath, normalizedParent, StringComparison.Ordinal);

        string prefix = normalizedParent.EndsWith('\\') ? normalizedParent : normalizedParent + "\\";
        return normalizedPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>Отрезает последний сегмент нормализованного пути. Пусто — если дальше некуда.</summary>
    public static string ParentOfNormalized(string normalizedPath)
    {
        if (normalizedPath.Length == 0) return string.Empty;
        int index = normalizedPath.LastIndexOf('\\');
        if (index <= 2) return string.Empty; // "c:\" и короче
        return normalizedPath.Substring(0, index);
    }

    public static bool IsUnder(string path, string parent)
    {
        string p = Normalize(path);
        string q = Normalize(parent);
        if (p.Length == 0 || q.Length == 0) return false;
        if (p.Equals(q, StringComparison.Ordinal)) return true;
        return p.StartsWith(q.EndsWith('\\') ? q : q + "\\", StringComparison.Ordinal);
    }

    public static string LeafName(string path)
    {
        string normalized = TrimTrailingSlash(Expand(path));
        if (string.IsNullOrEmpty(normalized)) return string.Empty;
        int index = normalized.LastIndexOfAny(new[] { '\\', '/' });
        return index < 0 ? normalized : normalized.Substring(index + 1);
    }

    public static string Friendly(string path) => Expand(path);

    public static bool Exists(string path)
    {
        try
        {
            string p = Expand(path);
            if (string.IsNullOrEmpty(p)) return false;
            return Directory.Exists(p) || File.Exists(p);
        }
        catch { return false; }
    }

    public static bool IsDirectory(string path)
    {
        try
        {
            string p = Expand(path);
            return !string.IsNullOrEmpty(p) && Directory.Exists(p);
        }
        catch { return false; }
    }

    public static string Shorten(string path, int maxLength)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= maxLength) return path;
        int head = maxLength / 3;
        int tail = maxLength - head - 3;
        var sb = new StringBuilder(maxLength + 8);
        sb.Append(path.AsSpan(0, head));
        sb.Append("...");
        sb.Append(path.AsSpan(path.Length - tail));
        return sb.ToString();
    }
}

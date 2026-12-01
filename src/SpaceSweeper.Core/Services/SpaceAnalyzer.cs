using System.Buffers;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

/// <summary>Определяет категории для узлов карты места и собирает сводку «что занимает больше всего».</summary>
public sealed class SpaceAnalyzer
{
    private readonly AppCatalog _catalog;
    private readonly Dictionary<string, (string Name, string Launcher)> _gameByPath = new(StringComparer.OrdinalIgnoreCase);

    public SpaceAnalyzer(AppCatalog catalog) => _catalog = catalog;

    public void IndexCatalog()
    {
        _gameByPath.Clear();
        foreach (InstalledGame game in _catalog.Games)
        {
            string key = Paths.Normalize(game.InstallPath);
            if (key.Length > 0) _gameByPath[key] = (game.Name, game.Launcher);
        }
    }

    /// <summary>Маркеры каталогов лаунчеров в уже нормализованном виде.</summary>
    private static readonly string[] NormalizedMarkers = AppCatalog.LauncherFolderMarkers
        .Select(Paths.Normalize)
        .Where(m => m.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static readonly Dictionary<string, Dictionary<string, SpaceCategory>> KnownFoldersByProfile =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object KnownFoldersGate = new();

    /// <summary>Проставляет категории и названия продуктов по всему дереву.</summary>
    public void Classify(SpaceNode root)
    {
        string userProfile = Paths.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Dictionary<string, SpaceCategory> knownFolders = KnownUserFolders(userProfile);

        ClassifyNode(root, knownFolders, userProfile);
    }

    private void ClassifyNode(SpaceNode node, Dictionary<string, SpaceCategory> knownFolders, string userProfile)
    {
        foreach (SpaceNode child in node.Children)
        {
            // Словари сравнивают ключи без учёта регистра, поэтому нормализовать путь на каждом узле
            // не нужно: нормализация остаётся только для редких путей с «%переменной%», кавычкой,
            // прямым слэшем или хвостовым обратным слэшем.
            string key = NormalizeKeyIfNeeded(child.Path);

            if (_gameByPath.TryGetValue(key, out var game))
            {
                child.Category = SpaceCategory.Games;
                child.ProductName = game.Name;
                child.Owner = game.Launcher;
            }
            else if (knownFolders.TryGetValue(key, out SpaceCategory category))
            {
                child.Category = category;
            }
            else
            {
                child.Category = GuessCategory(child, node.Path, userProfile);
            }

            if (child.IsDirectory)
                ClassifyNode(child, knownFolders, userProfile);
        }
    }

    /// <summary>Путь в том виде, в каком он годится ключом словаря: нормализуем только необычные случаи.</summary>
    private static string NormalizeKeyIfNeeded(string path)
    {
        if (path.Length == 0) return string.Empty;

        char first = path[0];
        char last = path[^1];
        if (last == '\\' || last == '"' || char.IsWhiteSpace(first) || char.IsWhiteSpace(last) ||
            path.IndexOf('%') >= 0 || path.IndexOf('/') >= 0)
            return Paths.Normalize(path);

        return path;
    }

    private static Dictionary<string, SpaceCategory> KnownUserFolders(string userProfile)
    {
        // Набор личных папок не меняется между сканированиями: собираем его один раз на профиль.
        lock (KnownFoldersGate)
        {
            if (KnownFoldersByProfile.TryGetValue(userProfile, out Dictionary<string, SpaceCategory>? cached))
                return cached;

            var map = new Dictionary<string, SpaceCategory>(StringComparer.OrdinalIgnoreCase);

            void Add(string folder, SpaceCategory category)
            {
                try
                {
                    string path = Paths.Normalize(Path.Combine(userProfile, folder));
                    if (path.Length > 0) map[path] = category;
                }
                catch { }
            }

            Add("Downloads", SpaceCategory.Downloads);
            Add("Загрузки", SpaceCategory.Downloads);
            Add("Documents", SpaceCategory.Documents);
            Add("Документы", SpaceCategory.Documents);
            Add("Pictures", SpaceCategory.Pictures);
            Add("Изображения", SpaceCategory.Pictures);
            Add("Music", SpaceCategory.Music);
            Add("Музыка", SpaceCategory.Music);
            Add("Videos", SpaceCategory.Videos);
            Add("Видео", SpaceCategory.Videos);
            Add("Desktop", SpaceCategory.Desktop);
            Add("Рабочий стол", SpaceCategory.Desktop);
            Add("AppData", SpaceCategory.Caches);

            KnownFoldersByProfile[userProfile] = map;
            return map;
        }
    }

    private static SpaceCategory GuessCategory(SpaceNode node, string rootPath, string userProfile)
    {
        // Пути из дерева приходят от файловой системы: кавычек, прямых слэшей и хвостового «\»
        // в них нет, поэтому полная нормализация нужна только необычным путям — она же раскрывает
        // «%переменные%» и срезает лишние кавычки, то есть результат совпадает с прежним поведением.
        string source = NormalizeKeyIfNeeded(node.Path);
        if (source.Length == 0) return SpaceCategory.Other;

        // Раньше путь понижался в регистре через Paths.Normalize: это новая строка на каждый узел
        // (163 МБ мусора на 109 тыс. узлов). Здесь тот же результат получается без единой аллокации.
        char[] rented = ArrayPool<char>.Shared.Rent(Math.Max(source.Length, 1));

        try
        {
            Span<char> buffer = rented.AsSpan(0, source.Length);
            source.AsSpan().ToLowerInvariant(buffer);
            ReadOnlySpan<char> lower = buffer;

            if (lower.Contains(@"\appdata\local\temp", StringComparison.Ordinal) ||
                lower.Contains(@"\appdata\locallow", StringComparison.Ordinal) ||
                lower.Contains(@"\appdata\local\packages", StringComparison.Ordinal) ||
                lower.EndsWith(@"\appdata\local", StringComparison.Ordinal) ||
                lower.Contains(@"\appdata\roaming", StringComparison.Ordinal) ||
                lower.EndsWith(@"\appdata", StringComparison.Ordinal))
                return SpaceCategory.Caches;

            // Игры определяются по каталогам лаунчеров — так папка попадает в свою категорию,
            // даже если игра не значится в списке установленных.
            foreach (string marker in NormalizedMarkers)
            {
                if (lower.Contains(marker.AsSpan(), StringComparison.Ordinal))
                    return SpaceCategory.Games;
            }

            if (lower.Contains(@"\program files", StringComparison.Ordinal) ||
                lower.Contains(@"\programdata", StringComparison.Ordinal))
                return SpaceCategory.Applications;

            if (lower.Contains(@"\$recycle.bin", StringComparison.Ordinal) ||
                lower.Contains(@"\system volume information", StringComparison.Ordinal))
                return SpaceCategory.System;

            if (lower.Contains(@"\windows\", StringComparison.Ordinal) ||
                lower.EndsWith(@"\windows", StringComparison.Ordinal))
                return SpaceCategory.System;

            // Проверка «путь лежит внутри …\Downloads» отсюда убрана как избыточная: она срабатывает
            // только тогда, когда путь уже содержит «\downloads», то есть когда условие ниже и так истинно.
            if (lower.Contains(@"\downloads", StringComparison.Ordinal))
                return SpaceCategory.Downloads;

            return SpaceCategory.Other;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>Один проход по дереву: собирает размеры для указанных нормализованных путей.</summary>
    public static Dictionary<string, long> CollectMatchingSizes(SpaceNode root, IReadOnlyCollection<string> normalizedPaths)
    {
        var wanted = new HashSet<string>(normalizedPaths, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return result;

        var stack = new Stack<SpaceNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            SpaceNode node = stack.Pop();
            if (node.IsDirectory)
            {
                string key = Paths.Normalize(node.Path);
                if (key.Length > 0 && wanted.Contains(key))
                    result[key] = node.Size;
            }

            foreach (SpaceNode child in node.Children)
                stack.Push(child);
        }

        return result;
    }

    /// <summary>Собирает плоский список самых крупных потребителей места без вложенных повторов.</summary>
    public static List<SpaceNode> TopItems(SpaceNode root, SpaceCategory? category, int take)
    {
        var results = new List<SpaceNode>();
        Collect(root, category, results, depth: 0, maxDepth: 4);
        return RemoveNestedDuplicates(results).Take(take).ToList();
    }

    private static void Collect(SpaceNode node, SpaceCategory? category, List<SpaceNode> results, int depth, int maxDepth)
    {
        if (node.IsDirectory && depth > 0)
        {
            if (category is null || node.Category == category)
                results.Add(node);
        }

        if (depth >= maxDepth) return;

        foreach (SpaceNode child in node.Children)
        {
            if (child.IsDirectory)
                Collect(child, category, results, depth + 1, maxDepth);
        }
    }

    /// <summary>
    /// Суммы по категориям. Каждому узлу достаётся только его «собственный» объём
    /// (файлы, лежащие прямо в нём), поэтому суммы категорий точно складываются в общий размер.
    /// Файлы, лежащие прямо в корне сканирования, попадают в <see cref="SpaceCategory.Other"/>:
    /// у самого корня категории нет, но каждый байт дерева должен быть отнесён ровно один раз.
    /// </summary>
    public static Dictionary<SpaceCategory, long> SumByCategory(SpaceNode root)
    {
        var totals = new Dictionary<SpaceCategory, long>();
        var stack = new Stack<SpaceNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            SpaceNode node = stack.Pop();

            if (node.IsDirectory)
            {
                // Собственный объём папки — это её файлы; объём подпапок считается отдельно.
                long subdirectorySize = 0;
                foreach (SpaceNode child in node.Children)
                {
                    if (!child.IsDirectory) continue;
                    subdirectorySize += child.Size;
                    stack.Push(child);
                }

                // Сам корень — не категория: его собственные файлы (архивы, образы, фильмы прямо в D:\)
                // относим к явному «Прочее», иначе эти байты не попадали ни в одну категорию и сумма
                // категорий была меньше объёма дерева, а доли не давали 100% (D-04 / CORE-D7).
                SpaceCategory category = ReferenceEquals(node, root) ? SpaceCategory.Other : node.Category;

                long own = node.Size - subdirectorySize;
                if (own > 0)
                    totals[category] = totals.GetValueOrDefault(category) + own;
            }
        }

        return totals;
    }

    /// <summary>
    /// Самые крупные папки без «матpёшек»: вложенная папка, которая почти целиком
    /// повторяет уже добавленную родительскую, отбрасывается.
    /// Ближайший принятый предок ищется по словарю путей, а не перебором всех пар:
    /// на большом диске перебор пар блокировал интерфейс на десятки секунд.
    /// </summary>
    public static List<SpaceNode> RemoveNestedDuplicates(IEnumerable<SpaceNode> nodes)
    {
        var accepted = new List<SpaceNode>();
        var acceptedByPath = new Dictionary<string, SpaceNode>(StringComparer.Ordinal);

        foreach (SpaceNode candidate in nodes.OrderByDescending(n => n.Size))
        {
            string key = Paths.Normalize(candidate.Path);
            if (key.Length > 0 && acceptedByPath.ContainsKey(key)) continue;

            SpaceNode? ancestor = FindNearestAccepted(key, acceptedByPath);

            if (ancestor is null)
            {
                AddAccepted(candidate, key, accepted, acceptedByPath);
                continue;
            }

            // Ребёнок занимает почти всё место родителя — показывать оба смысла нет.
            bool nearlySame = ancestor.Size > 0 && candidate.Size >= ancestor.Size * 0.9;
            if (!nearlySame)
            {
                AddAccepted(candidate, key, accepted, acceptedByPath);
            }
            else if (candidate.ProductName is not null && ancestor.ProductName is null)
            {
                // Игра с названием информативнее безымянной папки лаунчера.
                accepted.Remove(ancestor);
                string oldKey = Paths.Normalize(ancestor.Path);
                if (oldKey.Length > 0) acceptedByPath.Remove(oldKey);
                AddAccepted(candidate, key, accepted, acceptedByPath);
            }
        }

        return accepted.OrderByDescending(n => n.Size).ToList();
    }

    private static void AddAccepted(SpaceNode node, string key, List<SpaceNode> accepted,
        Dictionary<string, SpaceNode> acceptedByPath)
    {
        accepted.Add(node);
        if (key.Length > 0) acceptedByPath[key] = node;
    }

    /// <summary>Ближайший принятый предок: поднимаемся по родительским путям, не перебирая список.</summary>
    private static SpaceNode? FindNearestAccepted(string normalizedPath, Dictionary<string, SpaceNode> acceptedByPath)
    {
        if (normalizedPath.Length == 0 || acceptedByPath.Count == 0) return null;

        string current = normalizedPath;
        for (int guard = 0; guard < 512; guard++)
        {
            string parent = Paths.ParentOfNormalized(current);
            if (parent.Length == 0) return null;
            if (acceptedByPath.TryGetValue(parent, out SpaceNode? node)) return node;
            current = parent;
        }

        return null;
    }
}

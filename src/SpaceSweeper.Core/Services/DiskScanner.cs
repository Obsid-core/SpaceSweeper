using System.Collections.Concurrent;
using System.Diagnostics;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.Core.Services;

public sealed class ScanProgress
{
    public long FoldersScanned { get; init; }
    public long FilesScanned { get; init; }
    public long BytesScanned { get; init; }
    public string CurrentPath { get; init; } = string.Empty;
    public double Fraction { get; init; }
    public string Phase { get; init; } = string.Empty;
}

public sealed class ScanOptions
{
    public int MaxDepth { get; init; } = 32;
    public bool ExcludeSystem { get; init; } = true;
    public int Parallelism { get; init; } = Math.Max(4, Environment.ProcessorCount);
    public long ProgressIntervalMs { get; init; } = 120;

    /// <summary>Пользовательские исключения: эти папки не обходятся.</summary>
    public IReadOnlyList<string> ExtraExclusions { get; init; } = Array.Empty<string>();
}

/// <summary>Многопоточный обход диска с построением дерева размеров и учётом прогресса.</summary>
public sealed class DiskScanner
{
    private readonly object _progressGate = new();
    private long _folders;
    private long _files;
    private long _bytes;
    private long _lastReportTicks;
    private string _current = string.Empty;
    private volatile bool _cancelRequested;

    /// <summary>Параметры перечисления: скрытые и системные записи не пропускаем — ровно как раньше.</summary>
    private static readonly EnumerationOptions Enumeration = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0
    };

    /// <summary>Исключения пользователя, нормализованные один раз на сканирование.</summary>
    private string[] _exclusions = Array.Empty<string>();

    public event Action<ScanProgress>? ProgressChanged;

    public void Cancel() => _cancelRequested = true;

    public async Task<SpaceNode> ScanAsync(string rootPath, ScanOptions options, CancellationToken token = default)
    {
        _cancelRequested = false;
        Interlocked.Exchange(ref _folders, 0);
        Interlocked.Exchange(ref _files, 0);
        Interlocked.Exchange(ref _bytes, 0);

        string root = Path.GetFullPath(rootPath);
        var rootNode = new SpaceNode
        {
            Path = root,
            Name = root.TrimEnd('\\'),
            IsDirectory = true,
            Depth = 0,
            Category = SpaceCategory.Other
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var reg = linked.Token.Register(() => _cancelRequested = true);

        var pending = new ConcurrentBag<(SpaceNode Parent, string Dir, int Depth)>();
        pending.Add((rootNode, root, 0));

        // Пользовательские исключения нормализуются один раз на сканирование, а не на каждый каталог.
        _exclusions = options.ExtraExclusions.Count == 0
            ? Array.Empty<string>()
            : options.ExtraExclusions.Select(Paths.Normalize).Where(e => e.Length > 0).ToArray();

        try
        {
            await Task.Run(() => WalkLevel(pending, options, linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Отмена — штатное завершение: возвращаем то, что успели обойти,
            // чтобы интерфейс показал частичный результат, а не ошибку.
        }
        catch (AggregateException aggregate) when (aggregate.InnerExceptions.All(e => e is OperationCanceledException))
        {
        }

        ComputeFractions(rootNode);
        return rootNode;
    }

    private void WalkLevel(ConcurrentBag<(SpaceNode Parent, string Dir, int Depth)> level, ScanOptions options, CancellationToken token)
    {
        while (!level.IsEmpty && !_cancelRequested)
        {
            var next = new ConcurrentBag<(SpaceNode Parent, string Dir, int Depth)>();

            try
            {
                Parallel.ForEach(level,
                    new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism, CancellationToken = token },
                    item => ProcessDirectory(item.Parent, item.Dir, item.Depth, options, next, token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (AggregateException aggregate)
                when (aggregate.InnerExceptions.All(e => e is OperationCanceledException))
            {
                return;
            }

            level = next;
        }
    }

    private void ProcessDirectory(SpaceNode parent, string dir, int depth, ScanOptions options,
        ConcurrentBag<(SpaceNode Parent, string Dir, int Depth)> next, CancellationToken token)
    {
        if (_cancelRequested || token.IsCancellationRequested) return;
        Interlocked.Increment(ref _folders);
        _current = dir;

        IEnumerable<FileSystemInfo> entries;
        try
        {
            var info = new DirectoryInfo(Paths.ToLong(dir));
            entries = info.EnumerateFileSystemInfos("*", Enumeration);
        }
        catch
        {
            return;
        }

        var children = new List<SpaceNode>();
        try
        {
            foreach (FileSystemInfo entry in entries)
            {
                if (_cancelRequested) break;

                try
                {
                    FileAttributes attrs = entry.Attributes;

                    if (attrs.HasFlag(FileAttributes.ReparsePoint))
                    {
                        // Симлинки/точки соединения не разворачиваем — иначе циклы и гигантские размеры.
                        continue;
                    }

                    if (SystemPaths.BlockedNames.Contains(entry.Name)) continue;

                    if (attrs.HasFlag(FileAttributes.Directory))
                    {
                        if (options.ExcludeSystem && SystemPaths.IsProtected(entry.FullName)) continue;
                        if (IsExcluded(entry.FullName)) continue;

                        if (depth + 1 > options.MaxDepth)
                        {
                            // Дальше не идём, но размер считаем, иначе итог по диску окажется заниженным.
                            (long deepSize, long deepFiles) = CleanupMeasurer.MeasureDirectory(entry.FullName);
                            var deepNode = new SpaceNode
                            {
                                Path = entry.FullName,
                                Name = entry.Name,
                                IsDirectory = true,
                                Size = deepSize,
                                FileCount = deepFiles,
                                Depth = depth + 1,
                                LastWriteUtc = ToUnix(entry.LastWriteTimeUtc)
                            };
                            children.Add(deepNode);
                            continue;
                        }

                        var child = new SpaceNode
                        {
                            Path = entry.FullName,
                            Name = entry.Name,
                            IsDirectory = true,
                            Depth = depth + 1,
                            LastWriteUtc = ToUnix(entry.LastWriteTimeUtc)
                        };
                        children.Add(child);
                        next.Add((child, entry.FullName, depth + 1));
                    }
                    else
                    {
                        long length = 0;
                        try
                        {
                            length = entry is FileInfo fi ? fi.Length : 0;
                        }
                        catch
                        {
                            length = 0;
                        }

                        Interlocked.Increment(ref _files);
                        Interlocked.Add(ref _bytes, length);

                        var child = new SpaceNode
                        {
                            Path = entry.FullName,
                            Name = entry.Name,
                            IsDirectory = false,
                            Size = length,
                            FileCount = 1,
                            Depth = depth + 1,
                            LastWriteUtc = ToUnix(entry.LastWriteTimeUtc)
                        };
                        children.Add(child);
                    }
                }
                catch
                {
                    // Отдельный файл может быть недоступен — пропускаем.
                }
            }
        }
        catch
        {
            // Перечисление может прерваться — используем то, что успели собрать.
        }

        if (children.Count > 0)
        {
            lock (parent.Children)
            {
                parent.Children.AddRange(children);
            }
        }

        RaiseProgress();
    }

    /// <summary>Папка исключена пользователем из сканирования.</summary>
    private bool IsExcluded(string path)
    {
        if (_exclusions.Length == 0) return false;
        string normalized = Paths.Normalize(path);
        if (normalized.Length == 0) return false;

        foreach (string excluded in _exclusions)
        {
            if (normalized.Equals(excluded, StringComparison.Ordinal)) return true;
            if (normalized.StartsWith(excluded + "\\", StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private void RaiseProgress()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastReportTicks);
        long interval = Stopwatch.Frequency / 10; // не чаще 10 раз в секунду
        if (now - last < interval) return;
        Interlocked.Exchange(ref _lastReportTicks, now);

        var handler = ProgressChanged;
        if (handler is null) return;

        handler(new ScanProgress
        {
            FoldersScanned = Interlocked.Read(ref _folders),
            FilesScanned = Interlocked.Read(ref _files),
            BytesScanned = Interlocked.Read(ref _bytes),
            CurrentPath = _current,
            Phase = "Сканирование"
        });
    }

    /// <summary>Считает размеры папок снизу вверх и доли от общего объёма.</summary>
    public static void ComputeFractions(SpaceNode node)
    {
        Aggregate(node);
        double total = node.Size <= 0 ? 1 : node.Size;
        ApplyFraction(node, total);
    }

    private static void Aggregate(SpaceNode node)
    {
        if (!node.IsDirectory)
        {
            if (node.Size < 0) node.Size = 0;
            node.FileCount = 1;
            return;
        }

        // Папка без обойдённых детей сохраняет уже измеренный размер:
        // это либо пустая папка, либо узел, до которого не дошли из-за ограничения глубины.
        if (node.Children.Count == 0)
        {
            if (node.Size < 0) node.Size = 0;
            return;
        }

        long size = 0;
        long files = 0;
        long folders = 0;

        foreach (SpaceNode child in node.Children)
        {
            Aggregate(child);
            size += child.Size;
            files += child.FileCount;
            folders += child.FolderCount + (child.IsDirectory ? 1 : 0);
        }

        node.Size = size;
        node.FileCount = files;
        node.FolderCount = folders;
    }

    private static void ApplyFraction(SpaceNode node, double total)
    {
        node.SizeFraction = total <= 0 ? 0 : node.Size / total;
        foreach (SpaceNode child in node.Children)
            ApplyFraction(child, total);
    }

    private static long ToUnix(DateTime utc)
    {
        try { return new DateTimeOffset(utc.ToUniversalTime()).ToUnixTimeSeconds(); }
        catch { return 0; }
    }
}

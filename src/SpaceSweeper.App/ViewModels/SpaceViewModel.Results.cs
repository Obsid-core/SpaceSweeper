using System.Collections.ObjectModel;
using SpaceSweeper.Core.Models;

namespace SpaceSweeper.App.ViewModels;

public sealed partial class SpaceViewModel
{
    private const int SearchLimit = 100;
    private const int FolderListLimit = 60;
    private CancellationTokenSource? _searchCancellation;
    private string _searchQuery = string.Empty;
    private string _searchStatus = string.Empty;

    public ObservableCollection<SpaceNode> MapPath { get; } = new();
    public SpaceNode? MapRoot => MapPath.LastOrDefault();
    public bool HasResults => MapPath.Count > 0;
    public string ResultsDriveText => HasResults ? $"Результаты для {MapPath[0].Path.TrimEnd('\\', '/')}" : string.Empty;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);
    public string ResultListTitle => HasSearchQuery ? "Результаты поиска" :
        MapPath.Count <= 1 ? "Что занимает больше всего" :
        MapRoot!.Children.Count > FolderListLimit ? "Крупнейшее в папке" : "Содержимое папки";
    public string EmptyResultsText => HasSearchQuery ? string.Empty :
        HasResults ? "Подходящих элементов нет" : "Здесь появятся крупнейшие папки после сканирования";

    public Mvvm.RelayCommand OpenMapFolderCommand { get; }
    public Mvvm.RelayCommand NavigateMapCommand { get; }
    public Mvvm.RelayCommand ClearSearchCommand { get; }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!SetProperty(ref _searchQuery, value)) return;
            OnPropertyChanged(nameof(HasSearchQuery));
            OnPropertyChanged(nameof(ResultListTitle));
            OnPropertyChanged(nameof(EmptyResultsText));
            RefreshResultList();
        }
    }

    public string SearchStatus
    {
        get => _searchStatus;
        private set => SetProperty(ref _searchStatus, value);
    }

    private bool CanOpenMapFolder(object? parameter) =>
        parameter is SpaceNode { IsDirectory: true, Children.Count: > 0 } folder &&
        MapRoot?.Children.Contains(folder) == true;

    private void OpenMapFolder(object? parameter)
    {
        if (parameter is not SpaceNode folder || !CanOpenMapFolder(folder)) return;
        MapPath.Add(folder);
        NotifyMapChanged();
    }

    private void NavigateMap(object? parameter)
    {
        if (parameter is not SpaceNode ancestor) return;
        int index = MapPath.IndexOf(ancestor);
        if (index < 0 || index == MapPath.Count - 1) return;
        for (int i = MapPath.Count - 1; i > index; i--) MapPath.RemoveAt(i);
        NotifyMapChanged();
    }

    private void NotifyMapChanged()
    {
        OnPropertyChanged(nameof(MapRoot));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultsDriveText));
        OnPropertyChanged(nameof(ResultListTitle));
        OnPropertyChanged(nameof(EmptyResultsText));
        NavigateMapCommand.RaiseCanExecuteChanged();
        if (!HasSearchQuery) ApplyFilter();
    }

    private void ResetResults()
    {
        MapPath.Clear();
        TopItems.Clear();
        SearchQuery = string.Empty;
        NotifyMapChanged();
    }

    private async void RefreshResultList()
    {
        _searchCancellation?.Cancel();
        if (!HasSearchQuery || !HasResults)
        {
            _searchCancellation = null;
            SearchStatus = string.Empty;
            ApplyFilter();
            return;
        }

        using var search = new CancellationTokenSource();
        _searchCancellation = search;
        SpaceNode root = MapPath[0];
        string query = SearchQuery.Trim();
        string category = SelectedFilter;
        FilteredItems.Clear();
        OnPropertyChanged(nameof(HasTopItems));
        SearchStatus = "Ищу по результатам сканирования…";
        try
        {
            await Task.Delay(180, search.Token);
            var (items, count) = await Task.Run(() => FindMatches(root, query, category, search.Token), search.Token);
            if (!ReferenceEquals(_searchCancellation, search) || search.IsCancellationRequested) return;
            foreach (SpaceNode match in items)
                FilteredItems.Add(new TopItemViewModel(match));
            OnPropertyChanged(nameof(HasTopItems));
            SearchStatus = count == 0 ? "Совпадений нет" :
                count > SearchLimit ? $"Найдено {count:N0}. Показаны {SearchLimit} крупнейших." : $"Найдено: {count:N0}";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_searchCancellation, search)) _searchCancellation = null;
        }
    }

    private static (List<SpaceNode> Items, int Count) FindMatches(SpaceNode root, string query, string category, CancellationToken token)
    {
        var matches = new PriorityQueue<SpaceNode, long>();
        var pending = new Stack<SpaceNode>();
        pending.Push(root);
        bool matchPath = query.Contains('\\') || query.Contains('/');
        if (matchPath) query = query.Replace('/', '\\');
        int count = 0;

        while (pending.TryPop(out SpaceNode? node))
        {
            token.ThrowIfCancellationRequested();
            foreach (SpaceNode child in node.Children) pending.Push(child);
            if (ReferenceEquals(node, root) || (category != "Все" && CategoryNames.Of(node.Category) != category)) continue;
            bool matchesQuery = matchPath
                ? node.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
                : node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    node.ProductName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            if (!matchesQuery) continue;

            count++;
            if (matches.Count < SearchLimit) matches.Enqueue(node, node.Size);
            else matches.EnqueueDequeue(node, node.Size);
        }

        return (matches.UnorderedItems.Select(item => item.Element).OrderByDescending(node => node.Size).ToList(), count);
    }
}

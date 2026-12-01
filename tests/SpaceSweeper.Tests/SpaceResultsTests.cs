using SpaceSweeper.App.ViewModels;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Services;

namespace SpaceSweeper.Tests;

public sealed class SpaceResultsTests
{
    [Fact]
    public async Task Breadcrumbs_open_folders_and_return_to_any_ancestor()
    {
        using var tree = new TempTree();
        tree.AddFile("SteamLibrary/steamapps/game.bin", 512);
        var viewModel = await ScanAsync(tree.Root);

        SpaceNode root = Assert.Single(viewModel.MapPath);
        SpaceNode library = Assert.Single(root.Children);
        SpaceNode apps = Assert.Single(library.Children);
        viewModel.OpenMapFolderCommand.Execute(library);
        viewModel.OpenMapFolderCommand.Execute(apps);

        Assert.Equal(new[] { root, library, apps }, viewModel.MapPath);
        Assert.Same(apps, viewModel.MapRoot);
        Assert.Equal("game.bin", Assert.Single(viewModel.FilteredItems).Node.Name);
        Assert.False(viewModel.OpenMapFolderCommand.CanExecute(apps.Children[0]));
        Assert.False(viewModel.NavigateMapCommand.CanExecute(apps));

        viewModel.NavigateMapCommand.Execute(root);
        Assert.Same(root, Assert.Single(viewModel.MapPath));
        Assert.Same(root, viewModel.MapRoot);
        Assert.Contains(tree.Root, viewModel.ResultsDriveText);
    }

    [Fact]
    public async Task Search_covers_other_folders_and_clearing_it_restores_the_open_folder()
    {
        using var tree = new TempTree();
        tree.AddFile("Games/game.bin", 1000);
        tree.AddFile("Images/Backup.ISO", 64);
        var viewModel = await ScanAsync(tree.Root);
        SpaceNode games = viewModel.MapRoot!.Children.Single(node => node.Name == "Games");
        viewModel.OpenMapFolderCommand.Execute(games);

        var searchFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SpaceViewModel.SearchStatus) &&
                viewModel.SearchStatus.StartsWith("Найдено:", StringComparison.Ordinal))
                searchFinished.TrySetResult();
        };
        viewModel.SearchQuery = ".iso";
        await searchFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("Backup.ISO", Assert.Single(viewModel.FilteredItems).Node.Name);
        Assert.Same(games, viewModel.MapRoot);
        viewModel.ClearSearchCommand.Execute(null);
        Assert.Equal("game.bin", Assert.Single(viewModel.FilteredItems).Node.Name);
    }

    private static async Task<SpaceViewModel> ScanAsync(string path)
    {
        var viewModel = new SpaceViewModel(new AppCatalog(), new AppLog()) { DriveRoot = path };
        var scanFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ScanCommand.CanExecuteChanged += (_, _) =>
        {
            if (viewModel.ScanCommand.CanExecute(null)) scanFinished.TrySetResult();
        };
        viewModel.ScanCommand.Execute(null);
        await scanFinished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(viewModel.HasResults, viewModel.StatusText);
        return viewModel;
    }
}

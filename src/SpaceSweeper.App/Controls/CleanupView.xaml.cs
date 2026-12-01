using System.Windows.Controls;
using SpaceSweeper.App.ViewModels;

namespace SpaceSweeper.App.Controls;

public partial class CleanupView : UserControl
{
    public CleanupView()
    {
        InitializeComponent();
    }

    private CleanupViewModel? ViewModel => DataContext as CleanupViewModel;
}

using System.Windows;
using System.Windows.Controls;

namespace SpaceSweeper.App.Controls;

public sealed class PageTitle : TextBlock
{
    internal static bool TransitionsEnabled => SystemParameters.ClientAreaAnimation &&
        !SystemParameters.HighContrast && Application.Current is not App { IsAutomatedRun: true };
}

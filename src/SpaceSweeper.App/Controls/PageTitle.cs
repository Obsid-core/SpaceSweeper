using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace SpaceSweeper.App.Controls;

public sealed class PageTitle : TextBlock
{
    internal static bool TransitionsEnabled => SystemParameters.ClientAreaAnimation &&
        !SystemParameters.HighContrast && Application.Current is not App { IsAutomatedRun: true };

    public PageTitle()
    {
        IsVisibleChanged += OnVisibilityChanged;
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue)
        {
            ClearValue(EffectProperty);
            return;
        }

        if (!IsLoaded || !TransitionsEnabled || RenderCapability.Tier == 0) return;

        var blur = new BlurEffect { KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        var sharpen = new DoubleAnimation(5, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        sharpen.Completed += (_, _) =>
        {
            if (ReferenceEquals(Effect, blur)) ClearValue(EffectProperty);
        };
        Effect = blur;
        blur.BeginAnimation(BlurEffect.RadiusProperty, sharpen);
    }
}

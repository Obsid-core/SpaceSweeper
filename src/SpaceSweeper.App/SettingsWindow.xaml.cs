using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SpaceSweeper.App.Controls;

namespace SpaceSweeper.App;

public partial class SettingsWindow : Window
{
    private readonly Point _sourceOnScreen;
    private readonly bool _animate;

    internal SettingsWindow(Window owner, FrameworkElement ownerSurface, FrameworkElement source)
    {
        InitializeComponent();
        Owner = owner;
        DataContext = owner.DataContext;
        WindowStartupLocation = WindowStartupLocation.Manual;

        Point surfaceOnScreen = ownerSurface.PointToScreen(new Point());
        var transform = PresentationSource.FromVisual(ownerSurface)?.CompositionTarget?.TransformFromDevice
            ?? Matrix.Identity;
        Point topLeft = transform.Transform(surfaceOnScreen);
        Left = topLeft.X;
        Top = topLeft.Y;
        Width = ownerSurface.ActualWidth;
        Height = ownerSurface.ActualHeight;
        SettingsCard.Width = Math.Min(700, Width - 48);
        SettingsCard.Height = Math.Min(590, Height - 48);

        _sourceOnScreen = source.PointToScreen(new Point(source.ActualWidth / 2, source.ActualHeight / 2));
        _animate = PageTitle.TransitionsEnabled;
        if (_animate)
        {
            SettingsCard.Opacity = 0;
            Backdrop.Opacity = 0;
        }
    }

    private void OnContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRendered;
        if (ShowActivated) CloseButton.Focus();
        if (!_animate) return;

        Point source = SettingsCard.PointFromScreen(_sourceOnScreen);
        var duration = TimeSpan.FromMilliseconds(420);
        Animate(CardOffset, TranslateTransform.XProperty, source.X - SettingsCard.ActualWidth / 2, 0, duration);
        Animate(CardOffset, TranslateTransform.YProperty, source.Y - SettingsCard.ActualHeight / 2, 0, duration);
        Animate(CardScale, ScaleTransform.ScaleXProperty, 0.06, 1, duration);
        Animate(CardScale, ScaleTransform.ScaleYProperty, 0.06, 1, duration);
        SettingsCard.Opacity = 1;
        Backdrop.Opacity = 1;
        Animate(SettingsCard, OpacityProperty, 0, 1, TimeSpan.FromMilliseconds(260));
        Animate(Backdrop, OpacityProperty, 0, 1, TimeSpan.FromMilliseconds(330));
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double from, double to, TimeSpan duration)
    {
        target.BeginAnimation(property, new DoubleAnimation(from, to, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnBackdropClick(object sender, MouseButtonEventArgs e) => Close();

    private void OnChangesClick(object sender, RoutedEventArgs e) =>
        SetChangesVisible(ChangesContent.Visibility != Visibility.Visible);

    internal void SetChangesVisible(bool showChanges)
    {
        PageHeading.Text = showChanges ? "Изменения" : "Настройки";
        ChangesButton.Content = showChanges ? "Назад" : "Измененно";
        SettingsSubtitle.Visibility = SettingsContent.Visibility = showChanges ? Visibility.Collapsed : Visibility.Visible;
        ChangesSubtitle.Visibility = ChangesContent.Visibility = showChanges ? Visibility.Visible : Visibility.Collapsed;
        if (showChanges) ChangesContent.ScrollToTop();
        if (ShowActivated) ChangesButton.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (ChangesContent.Visibility == Visibility.Visible) SetChangesVisible(false);
        else Close();
    }
}

using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using SpaceSweeper.App.Controls;

namespace SpaceSweeper.App;

public partial class SettingsWindow : Window
{
    private const double BackdropBlurRadius = 12;
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(225);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(175);

    private readonly UIElement _background;
    private readonly bool _animate;
    private BlurEffect? _backdropBlur;
    private Effect? _previousBackgroundEffect;
    private bool _animateBlur;
    private bool _closing;

    internal SettingsWindow(Window owner, FrameworkElement ownerSurface)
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
        const double edgeInset = 24;
        SettingsCard.Width = Math.Max(0, Math.Min(660, Width - 2 * edgeInset));
        SettingsCard.Height = Math.Max(0, Math.Min(560, Height - 2 * edgeInset));

        _background = owner.Content as UIElement ?? ownerSurface;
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
        ApplyBackgroundBlur();
        if (ShowActivated) CloseButton.Focus();
        if (!_animate) return;

        Animate(CardOffset, TranslateTransform.YProperty, 10, 0, OpenDuration);
        Animate(SettingsCard, OpacityProperty, 0, 1, OpenDuration);
        Animate(Backdrop, OpacityProperty, 0, 1, OpenDuration);
    }

    private void ApplyBackgroundBlur()
    {
        if (!ShowActivated || SystemParameters.HighContrast) return;

        _animateBlur = _animate && RenderCapability.Tier != 0;
        _previousBackgroundEffect = _background.Effect;
        _backdropBlur = new BlurEffect
        {
            Radius = _animateBlur ? 0 : BackdropBlurRadius,
            RenderingBias = RenderingBias.Performance
        };
        _background.SetCurrentValue(EffectProperty, _backdropBlur);
        if (_animateBlur)
            Animate(_backdropBlur, BlurEffect.RadiusProperty, 0, BackdropBlurRadius, OpenDuration);
    }

    private void RequestClose()
    {
        if (_closing) return;
        if (!_animate || !IsVisible || SettingsCard.Opacity <= 0)
        {
            Close();
            return;
        }

        _closing = true;
        SettingsCard.IsHitTestVisible = false;
        Animate(CardOffset, TranslateTransform.YProperty, CardOffset.Y, 7, CloseDuration);
        Animate(Backdrop, OpacityProperty, Backdrop.Opacity, 0, CloseDuration);
        if (_animateBlur && _backdropBlur is { } blur)
            Animate(blur, BlurEffect.RadiusProperty, blur.Radius, 0, CloseDuration);
        Animate(SettingsCard, OpacityProperty, SettingsCard.Opacity, 0, CloseDuration, (_, _) =>
        {
            if (IsVisible) Close();
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_backdropBlur is not null && ReferenceEquals(_background.Effect, _backdropBlur))
            _background.SetCurrentValue(EffectProperty, _previousBackgroundEffect);
        base.OnClosed(e);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double from, double to,
        TimeSpan duration, EventHandler? completed = null)
    {
        ((DependencyObject)target).SetValue(property, to);
        var transition = new DoubleAnimation(from, to, duration)
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        if (completed is not null) transition.Completed += completed;
        target.BeginAnimation(property, transition);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => RequestClose();

    private void OnBackdropClick(object sender, MouseButtonEventArgs e) => RequestClose();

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
        if (_closing)
        {
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (ChangesContent.Visibility == Visibility.Visible) SetChangesVisible(false);
        else RequestClose();
    }
}

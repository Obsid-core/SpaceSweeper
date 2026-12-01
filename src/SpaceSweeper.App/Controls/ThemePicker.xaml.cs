using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SpaceSweeper.App.Controls;

public partial class ThemePicker : UserControl
{
    private Window? _owner;

    public ThemePicker()
    {
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _owner = Window.GetWindow(this);
        if (_owner is null) return;

        _owner.PreviewMouseDown += OnOwnerMouseDown;
        _owner.Deactivated += OnOwnerDeactivated;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_owner is null) return;

        OptionsPopup.IsOpen = false;
        _owner.PreviewMouseDown -= OnOwnerMouseDown;
        _owner.Deactivated -= OnOwnerDeactivated;
        _owner = null;
    }

    private void OnThemeButtonClick(object sender, RoutedEventArgs e) =>
        OptionsPopup.IsOpen = !OptionsPopup.IsOpen;

    private void OnThemeButtonKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down) return;

        OptionsPopup.IsOpen = true;
        e.Handled = true;
    }

    private void OnOwnerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (OptionsPopup.IsOpen && !ThemeButton.IsMouseOver && !OptionsCard.IsMouseOver)
            OptionsPopup.IsOpen = false;
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e) => OptionsPopup.IsOpen = false;

    private void OnOptionsOpened(object? sender, EventArgs e)
    {
        var theme = (DataContext as MainViewModel)?.CurrentTheme ?? AppTheme.Dark;
        var selected = theme switch
        {
            AppTheme.Light => LightOption,
            AppTheme.Turquoise => TurquoiseOption,
            _ => DarkOption
        };
        selected.IsChecked = true;
        selected.Focus();

        if (!PageTitle.TransitionsEnabled) return;

        OptionsCard.BeginAnimation(OpacityProperty, Entrance(0, 1, 150));
        OptionsOffset.BeginAnimation(TranslateTransform.YProperty, Entrance(8, 0, 175));

        static DoubleAnimation Entrance(double from, double to, int milliseconds) =>
            new(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
    }

    private void OnOptionClick(object sender, RoutedEventArgs e) => Select((RadioButton)sender);

    private void OnOptionsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            OptionsPopup.IsOpen = false;
            ThemeButton.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is RadioButton option)
        {
            Select(option);
            e.Handled = true;
        }
    }

    private void Select(RadioButton option)
    {
        if (DataContext is MainViewModel viewModel && option.Tag is AppTheme theme)
            viewModel.SelectTheme(theme);

        OptionsPopup.IsOpen = false;
        ThemeButton.Focus();
    }
}

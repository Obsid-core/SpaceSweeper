using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SpaceSweeper.App.Controls;
using SpaceSweeper.App.ViewModels;

namespace SpaceSweeper.App;

public partial class MainWindow : Window
{
    private RadioButton? _hoveredNav;
    private double? _glassDestination;
    private bool _openingSettings;
    private bool _analysisOverlayRequested;
    private object? _analysisSource;
    private ICommand? _analysisCancel;
    private bool _scrollToAnalysis;
    private int _analysisOverlayVersion;
    private long _analysisOverlayOpened;
    private BlurEffect? _analysisBlur;
    private IInputElement? _focusBeforeAnalysis;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnViewModelChanged;
        Loaded += (_, _) => UpdateNavGlass();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnViewModelChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldViewModel)
        {
            oldViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            oldViewModel.Space.PropertyChanged -= OnAnalysisStateChanged;
            oldViewModel.Recommended.PropertyChanged -= OnAnalysisStateChanged;
            oldViewModel.Advanced.PropertyChanged -= OnAnalysisStateChanged;
        }
        if (e.NewValue is MainViewModel newViewModel)
        {
            newViewModel.PropertyChanged += OnViewModelPropertyChanged;
            newViewModel.Space.PropertyChanged += OnAnalysisStateChanged;
            newViewModel.Recommended.PropertyChanged += OnAnalysisStateChanged;
            newViewModel.Advanced.PropertyChanged += OnAnalysisStateChanged;
            UpdateThemeIcon(newViewModel.IsLightTheme, animate: false);
        }
        if (Application.Current is App app && double.IsFinite(app.Settings.SidebarWidth))
            SidebarColumn.Width = new GridLength(Math.Clamp(app.Settings.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
        UpdateNavGlass();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.Space.PropertyChanged -= OnAnalysisStateChanged;
            viewModel.Recommended.PropertyChanged -= OnAnalysisStateChanged;
            viewModel.Advanced.PropertyChanged -= OnAnalysisStateChanged;
        }
        if (Application.Current is App { IsAutomatedRun: false } app &&
            Math.Abs(app.Settings.SidebarWidth - SidebarColumn.ActualWidth) >= 1)
        {
            app.Settings.SidebarWidth = SidebarColumn.ActualWidth;
            app.Settings.Save();
        }
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActivePage)) UpdateNavGlass();
        if (e.PropertyName == nameof(MainViewModel.IsLightTheme) && sender is MainViewModel viewModel)
            UpdateThemeIcon(viewModel.IsLightTheme, PageTitle.TransitionsEnabled);
    }

    internal SettingsWindow CreateSettingsWindow() => new(this, MainSurface, SettingsButton);

    private async void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (_openingSettings || ViewModel is null) return;
        _openingSettings = true;
        try
        {
            if (PageTitle.TransitionsEnabled)
            {
                SettingsRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 180,
                    TimeSpan.FromMilliseconds(430))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
                await Task.Delay(105);
            }

            if (IsLoaded && IsVisible) CreateSettingsWindow().ShowDialog();
        }
        finally
        {
            _openingSettings = false;
        }
    }

    private void UpdateThemeIcon(bool light, bool animate)
    {
        double direction = light ? 1 : -1;
        AnimateThemeGlyph(SunGlyph, SunRotation, visible: !light, direction, animate);
        AnimateThemeGlyph(MoonGlyph, MoonRotation, visible: light, direction, animate);
    }

    private static void AnimateThemeGlyph(UIElement glyph, RotateTransform rotation, bool visible, double direction, bool animate)
    {
        double opacity = glyph.Opacity;
        double angle = visible && opacity < 0.01 ? -80 * direction : rotation.Angle;
        double targetOpacity = visible ? 1 : 0;
        double targetAngle = visible ? 0 : 80 * direction;
        glyph.Opacity = targetOpacity;
        rotation.Angle = targetAngle;
        TimeSpan duration = TimeSpan.FromMilliseconds(290);

        glyph.BeginAnimation(OpacityProperty, animate ? Transition(opacity, targetOpacity, duration) : null);
        rotation.BeginAnimation(RotateTransform.AngleProperty, animate ? Transition(angle, targetAngle, duration) : null);

        static DoubleAnimation Transition(double from, double to, TimeSpan duration) => new(from, to, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
    }

    private void OnNavInteraction(object sender, RoutedEventArgs e)
    {
        if (e.RoutedEvent == Mouse.MouseEnterEvent) _hoveredNav = sender as RadioButton;
        if (e.RoutedEvent == Mouse.MouseLeaveEvent || e.RoutedEvent == Keyboard.GotKeyboardFocusEvent)
            _hoveredNav = null;
        UpdateNavGlass();
    }

    private void OnNavFocusChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateNavGlass();

    private void UpdateNavGlass()
    {
        if (!IsLoaded) return;

        RadioButton? candidate = _hoveredNav ?? Keyboard.FocusedElement as RadioButton;
        RadioButton? target = candidate switch
        {
            RadioButton button when button == NavDrives || button == NavRecommended || button == NavAdvanced => button,
            _ => ViewModel?.ActivePage switch
            {
                "drives" => NavDrives,
                "recommended" => NavRecommended,
                "advanced" => NavAdvanced,
                _ => null
            }
        };

        if (target is null)
        {
            NavGlass.Visibility = Visibility.Collapsed;
            _glassDestination = null;
            return;
        }

        NavGlass.Visibility = Visibility.Visible;
        double destination = target.TranslatePoint(new Point(), NavItems).Y;
        if (destination == _glassDestination) return;

        double from = NavGlassOffset.Y;
        bool animate = _glassDestination.HasValue && PageTitle.TransitionsEnabled;
        _glassDestination = destination;
        NavGlassOffset.Y = destination;
        NavGlassOffset.BeginAnimation(TranslateTransform.YProperty, animate
            ? new DoubleAnimation(from, destination, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            }
            : null);
    }

    private void OnPageVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var page = (Grid)sender;
        if (!(bool)e.NewValue)
        {
            page.ClearValue(RenderTransformProperty);
            return;
        }

        if (!page.IsLoaded || !PageTitle.TransitionsEnabled) return;

        var offset = new TranslateTransform();
        page.RenderTransform = offset;
        offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0,
            TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void OnAnalyzeDrive(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DriveViewModel drive } ||
            ViewModel is not { } viewModel || viewModel.Space.IsBusy) return;

        viewModel.Drives.SelectedDrive = drive;
        viewModel.Space.DriveRoot = drive.Root;
        _scrollToAnalysis = true;
        if (viewModel.Space.ScanCommand.CanExecute(null)) viewModel.Space.ScanCommand.Execute(null);

        if (!viewModel.Space.IsBusy && !IsAnalysisOverlayVisible) RevealAnalysisResults();
    }

    internal bool IsAnalysisOverlayVisible => AnalysisOverlay.Visibility == Visibility.Visible;

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsAnalysisOverlayVisible)
        {
            if (_analysisCancel?.CanExecute(null) == true) _analysisCancel.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && !IsAnalysisOverlayVisible && ViewModel is { IsDrivesPage: true } viewModel)
        {
            if (viewModel.Space.ScanCommand.CanExecute(null)) viewModel.Space.ScanCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnAnalysisStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool busy;
        ICommand cancel;
        switch (sender)
        {
            case SpaceViewModel space when e.PropertyName == nameof(SpaceViewModel.IsBusy):
                busy = space.IsBusy;
                cancel = space.CancelCommand;
                break;
            case CleanupViewModel cleanup when e.PropertyName == nameof(CleanupViewModel.IsMeasuring):
                busy = cleanup.IsMeasuring;
                cancel = cleanup.CancelCommand;
                break;
            default:
                return;
        }
        if (_analysisOverlayRequested == busy || (!busy && !ReferenceEquals(_analysisSource, sender))) return;

        _analysisOverlayRequested = busy;
        int version = ++_analysisOverlayVersion;
        bool animate = PageTitle.TransitionsEnabled;

        if (busy)
        {
            _analysisSource = sender;
            _analysisCancel = cancel;
            ConfigureAnalysisOverlay(sender);
            _analysisOverlayOpened = Stopwatch.GetTimestamp();
            bool wasVisible = IsAnalysisOverlayVisible;
            if (!wasVisible) _focusBeforeAnalysis = Keyboard.FocusedElement;
            AnalysisOverlay.Visibility = Visibility.Visible;
            AnalysisProgress.IsIndeterminate = animate;
            MainSurface.IsEnabled = false;
            AnalysisOverlay.Focus();

            if (animate && RenderCapability.Tier != 0 && _analysisBlur is null)
            {
                _analysisBlur = new BlurEffect { Radius = 0, RenderingBias = RenderingBias.Performance };
                MainSurface.Effect = _analysisBlur;
            }

            var duration = TimeSpan.FromMilliseconds(240);
            AnimateAnalysis(AnalysisOverlay, OpacityProperty, wasVisible ? AnalysisOverlay.Opacity : 0, 1, duration, animate);
            AnimateAnalysis(AnalysisOffset, TranslateTransform.YProperty, wasVisible ? AnalysisOffset.Y : 14, 0, duration, animate);
            if (_analysisBlur is { } blur)
                AnimateAnalysis(blur, BlurEffect.RadiusProperty, blur.Radius, 9, duration, animate);
            return;
        }

        if (animate)
        {
            TimeSpan remaining = TimeSpan.FromMilliseconds(300) - Stopwatch.GetElapsedTime(_analysisOverlayOpened);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
            if (version != _analysisOverlayVersion || !IsLoaded) return;

            var duration = TimeSpan.FromMilliseconds(180);
            AnimateAnalysis(AnalysisOverlay, OpacityProperty, AnalysisOverlay.Opacity, 0, duration, animate);
            AnimateAnalysis(AnalysisOffset, TranslateTransform.YProperty, AnalysisOffset.Y, -6, duration, animate);
            if (_analysisBlur is { } blur)
                AnimateAnalysis(blur, BlurEffect.RadiusProperty, blur.Radius, 0, duration, animate);
            await Task.Delay(duration);
            if (version != _analysisOverlayVersion || !IsLoaded) return;
        }

        AnalysisOverlay.Visibility = Visibility.Collapsed;
        AnalysisProgress.IsIndeterminate = false;
        MainSurface.ClearValue(EffectProperty);
        _analysisBlur = null;
        _analysisSource = null;
        _analysisCancel = null;
        AnalysisCancelButton.Command = null;
        AnalysisPhase.ClearValue(TextBlock.TextProperty);
        AnalysisPhase.ClearValue(ToolTipProperty);
        AnalysisElapsed.ClearValue(TextBlock.TextProperty);
        AnalysisCounters.ClearValue(TextBlock.TextProperty);
        MainSurface.IsEnabled = true;
        if (animate && sender is SpaceViewModel { HasResults: true } && ResultsBody.IsVisible)
        {
            var duration = TimeSpan.FromMilliseconds(210);
            var offset = new TranslateTransform();
            ResultsBody.RenderTransform = offset;
            AnimateAnalysis(ResultsBody, OpacityProperty, 0.25, 1, duration, true);
            AnimateAnalysis(offset, TranslateTransform.YProperty, 8, 0, duration, true);
        }
        if (_scrollToAnalysis) RevealAnalysisResults();
        else _focusBeforeAnalysis?.Focus();
        _focusBeforeAnalysis = null;
    }

    private void ConfigureAnalysisOverlay(object source)
    {
        if (source is SpaceViewModel space)
        {
            AnalysisTitle.Text = $"Анализ диска {space.DriveRoot}";
            AnalysisPhase.SetBinding(TextBlock.TextProperty, new Binding(nameof(SpaceViewModel.PhaseText)) { Source = space });
            AnalysisPhase.SetBinding(ToolTipProperty, new Binding(nameof(SpaceViewModel.CurrentPath)) { Source = space });
            AnalysisElapsed.SetBinding(TextBlock.TextProperty, new Binding(nameof(SpaceViewModel.ElapsedText)) { Source = space });
            AnalysisCounters.SetBinding(TextBlock.TextProperty, new Binding(nameof(SpaceViewModel.ProgressCountersText)) { Source = space });
            AnalysisElapsed.Visibility = AnalysisCounters.Visibility = Visibility.Visible;
            AnalysisEscapeHint.Visibility = Visibility.Visible;
            AnalysisCancelButton.Visibility = Visibility.Collapsed;
            AnalysisCancelButton.Command = null;
        }
        else if (source is CleanupViewModel cleanup)
        {
            AnalysisTitle.Text = cleanup.HeaderText;
            AnalysisPhase.SetBinding(TextBlock.TextProperty, new Binding(nameof(CleanupViewModel.StatusText)) { Source = cleanup });
            AnalysisPhase.ClearValue(ToolTipProperty);
            AnalysisElapsed.ClearValue(TextBlock.TextProperty);
            AnalysisCounters.ClearValue(TextBlock.TextProperty);
            AnalysisElapsed.Visibility = AnalysisCounters.Visibility = Visibility.Collapsed;
            AnalysisEscapeHint.Visibility = Visibility.Collapsed;
            AnalysisCancelButton.Visibility = Visibility.Visible;
            AnalysisCancelButton.Command = cleanup.CancelCommand;
        }
    }

    private static void AnimateAnalysis(IAnimatable target, DependencyProperty property, double from, double to,
        TimeSpan duration, bool animate)
    {
        ((DependencyObject)target).SetValue(property, to);
        target.BeginAnimation(property, animate ? new DoubleAnimation(from, to, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        } : null);
    }

    private void RevealAnalysisResults()
    {
        _scrollToAnalysis = false;
        Dispatcher.InvokeAsync(() =>
        {
            if (IsAnalysisOverlayVisible || !AnalysisHeading.IsVisible) return;
            AnalysisHeading.Focus();
            double top = AnalysisHeading.TranslatePoint(new Point(), DrivesScroll).Y;
            DrivesScroll.ScrollToVerticalOffset(DrivesScroll.VerticalOffset + top - 20);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Двойной клик по элементу списка — открыть папку в проводнике.</summary>
    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return;
        if (sender is not FrameworkElement element) return;
        if (element.Tag is not TopItemViewModel item) return;
        if (ViewModel is null) return;

        ViewModel.Space.OpenInExplorerCommand.Execute(item);
    }

    /// <summary>A-07: тот же переход в проводник с клавиатуры — Enter на выбранной строке.</summary>
    private void OnItemKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (sender is not FrameworkElement element) return;
        if (element.Tag is not TopItemViewModel item) return;
        if (ViewModel is null) return;

        ViewModel.Space.OpenInExplorerCommand.Execute(item);
        e.Handled = true;
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SpaceSweeper.App.Controls;
using SpaceSweeper.App.ViewModels;

namespace SpaceSweeper.App;

public partial class MainWindow : Window
{
    private const int DwmUseImmersiveDarkModeLegacy = 19;
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;
    private const uint DwmColorDefault = 0xFFFFFFFF;

    private Grid? _visiblePage;
    private bool _pageFadingOut;
    private int _pageTransitionVersion;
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
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateNativeTitleBar();
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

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
            UpdateNativeTitleBar();
        }
        if (Application.Current is App app && double.IsFinite(app.Settings.SidebarWidth))
            SidebarColumn.Width = new GridLength(Math.Clamp(app.Settings.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
        UpdateNavigation(animate: false);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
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
        if (e.PropertyName == nameof(MainViewModel.ActivePage))
            UpdateNavigation(IsLoaded && PageTitle.TransitionsEnabled);
        if (e.PropertyName == nameof(MainViewModel.CurrentTheme)) UpdateNativeTitleBar();
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast)) return;
        if (Dispatcher.CheckAccess()) UpdateNativeTitleBar();
        else Dispatcher.InvokeAsync(UpdateNativeTitleBar);
    }

    private void UpdateNativeTitleBar()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;

        bool dark = ViewModel?.IsLightTheme != true && !SystemParameters.HighContrast;
        uint immersiveDarkMode = dark ? 1u : 0u;
        int result = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, in immersiveDarkMode, sizeof(uint));
        if (result < 0 && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985))
            DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeLegacy, in immersiveDarkMode, sizeof(uint));

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        // Explicit colors make the app title bar independent of the Windows app theme.
        // Clearing the override restores native light and high-contrast rendering.
        uint caption = dark && TryFindResource("BgBrush") is SolidColorBrush background
            ? ToColorRef(background.Color) : DwmColorDefault;
        uint text = dark && TryFindResource("TextBrush") is SolidColorBrush foreground
            ? ToColorRef(foreground.Color) : DwmColorDefault;
        DwmSetWindowAttribute(handle, DwmCaptionColor, in caption, sizeof(uint));
        DwmSetWindowAttribute(handle, DwmTextColor, in text, sizeof(uint));
    }

    private static uint ToColorRef(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in uint value, uint size);

    internal SettingsWindow CreateSettingsWindow() => new(this, MainSurface);

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (_openingSettings || ViewModel is null) return;
        _openingSettings = true;
        try
        {
            if (IsLoaded && IsVisible) CreateSettingsWindow().ShowDialog();
        }
        finally
        {
            _openingSettings = false;
        }
    }

    private Grid? RequestedPage => ViewModel?.ActivePage switch
    {
        "drives" => DrivesPage,
        "recommended" => RecommendedPage,
        "advanced" => AdvancedPage,
        _ => null
    };

    private void UpdateNavigation(bool animate)
    {
        Grid? target = RequestedPage;
        UpdateSelection(DrivesSelection, target == DrivesPage);
        UpdateSelection(RecommendedSelection, target == RecommendedPage);
        UpdateSelection(AdvancedSelection, target == AdvancedPage);

        if (!animate || _visiblePage is null || target is null)
        {
            ++_pageTransitionVersion;
            SetVisiblePage(target);
            RestorePageOpacity(0);
            return;
        }

        if (target == _visiblePage)
        {
            if (_pageFadingOut)
            {
                ++_pageTransitionVersion;
                RestorePageOpacity(190);
            }
            return;
        }

        if (_pageFadingOut) return;

        _pageFadingOut = true;
        PageHost.IsHitTestVisible = false;
        int version = ++_pageTransitionVersion;
        FadeNavigation(PageHost, 0, 105, (_, _) =>
        {
            if (version != _pageTransitionVersion || !IsLoaded) return;
            SetVisiblePage(RequestedPage);
            RestorePageOpacity(190);
        });

        void UpdateSelection(Border marker, bool selected)
        {
            double opacity = selected ? 1 : 0;
            if (!animate || (double)marker.GetAnimationBaseValue(OpacityProperty) != opacity)
                FadeNavigation(marker, opacity, animate ? 205 : 0);
        }
    }

    private void SetVisiblePage(Grid? page)
    {
        if (_visiblePage == page) return;
        if (_visiblePage is not null) _visiblePage.Visibility = Visibility.Collapsed;
        _visiblePage = page;
        if (page is not null) page.Visibility = Visibility.Visible;
    }

    private void RestorePageOpacity(int milliseconds)
    {
        _pageFadingOut = false;
        PageHost.IsHitTestVisible = true;
        FadeNavigation(PageHost, 1, milliseconds);
    }

    private static void FadeNavigation(UIElement element, double opacity, int milliseconds, EventHandler? completed = null)
    {
        double from = element.Opacity;
        element.Opacity = opacity;
        if (milliseconds == 0)
        {
            element.BeginAnimation(OpacityProperty, null);
            return;
        }

        var transition = new DoubleAnimation(from, opacity, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        if (completed is not null) transition.Completed += completed;
        element.BeginAnimation(OpacityProperty, transition);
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
            bool hideResults = animate && sender is SpaceViewModel;
            AnimateAnalysis(ResultsBody, OpacityProperty, ResultsBody.Opacity, hideResults ? 0 : 1,
                TimeSpan.FromMilliseconds(140), hideResults);
            return;
        }

        if (animate)
        {
            TimeSpan remaining = TimeSpan.FromMilliseconds(300) - Stopwatch.GetElapsedTime(_analysisOverlayOpened);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
            if (version != _analysisOverlayVersion || !IsLoaded) return;

            var duration = TimeSpan.FromMilliseconds(180);
            bool revealResults = sender is SpaceViewModel { HasResults: true } && ResultsBody.IsVisible;
            if (revealResults && _scrollToAnalysis)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (version == _analysisOverlayVersion) ScrollToAnalysisHeading();
                }, DispatcherPriority.Loaded);
                if (version != _analysisOverlayVersion || !IsLoaded) return;
            }

            AnimateAnalysis(AnalysisOverlay, OpacityProperty, AnalysisOverlay.Opacity, 0, duration, animate,
                completed: (_, _) => FinishOverlay());
            AnimateAnalysis(AnalysisOffset, TranslateTransform.YProperty, AnalysisOffset.Y, -6, duration, animate);
            if (_analysisBlur is { } blur)
                AnimateAnalysis(blur, BlurEffect.RadiusProperty, blur.Radius, 0, duration, animate);
            if (revealResults)
            {
                var revealDelay = duration - TimeSpan.FromMilliseconds(70);
                var revealDuration = TimeSpan.FromMilliseconds(210);
                var offset = new TranslateTransform();
                ResultsBody.RenderTransform = offset;
                AnimateAnalysis(ResultsBody, OpacityProperty, 0, 1, revealDuration, animate, revealDelay);
                AnimateAnalysis(offset, TranslateTransform.YProperty, 8, 0, revealDuration, animate, revealDelay);
            }
            else if (sender is SpaceViewModel)
            {
                AnimateAnalysis(ResultsBody, OpacityProperty, ResultsBody.Opacity, 1, duration, animate);
            }
            return;
        }

        FinishOverlay();

        void FinishOverlay()
        {
            if (version != _analysisOverlayVersion || !IsLoaded) return;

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
            if (!animate)
                AnimateAnalysis(ResultsBody, OpacityProperty, ResultsBody.Opacity, 1, TimeSpan.Zero, false);
            if (_scrollToAnalysis) RevealAnalysisResults();
            else _focusBeforeAnalysis?.Focus();
            _focusBeforeAnalysis = null;
        }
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
        TimeSpan duration, bool animate, TimeSpan delay = default, EventHandler? completed = null)
    {
        ((DependencyObject)target).SetValue(property, to);
        if (!animate)
        {
            target.BeginAnimation(property, null);
            return;
        }

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        AnimationTimeline transition;
        if (delay > TimeSpan.Zero)
        {
            var keyFrames = new DoubleAnimationUsingKeyFrames();
            keyFrames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            keyFrames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(delay)));
            keyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(delay + duration), easing));
            transition = keyFrames;
        }
        else
        {
            transition = new DoubleAnimation(from, to, duration) { EasingFunction = easing };
        }

        transition.FillBehavior = FillBehavior.Stop;
        if (completed is not null) transition.Completed += completed;
        target.BeginAnimation(property, transition);
    }

    private void RevealAnalysisResults()
    {
        _scrollToAnalysis = false;
        Dispatcher.InvokeAsync(() =>
        {
            if (IsAnalysisOverlayVisible || !AnalysisHeading.IsVisible) return;
            AnalysisHeading.RequestBringIntoView += SuppressHeadingBringIntoView;
            try
            {
                AnalysisHeading.Focus();
            }
            finally
            {
                AnalysisHeading.RequestBringIntoView -= SuppressHeadingBringIntoView;
            }
            ScrollToAnalysisHeading();
        }, DispatcherPriority.Loaded);
    }

    private void ScrollToAnalysisHeading()
    {
        double top = AnalysisHeading.TranslatePoint(new Point(), DrivesScroll).Y;
        DrivesScroll.SmoothScrollToVerticalOffset(DrivesScroll.VerticalOffset + top - 20);
    }

    private static void SuppressHeadingBringIntoView(object sender, RequestBringIntoViewEventArgs e) => e.Handled = true;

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

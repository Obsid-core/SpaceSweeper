using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SpaceSweeper.App.Controls;

public sealed class SmoothScrollViewer : ScrollViewer
{
    private const double LineHeight = 16;
    private const double WheelDeltaPerNotch = 120;
    private const double OffsetTolerance = 0.5;

    private bool _isScrolling;
    private long _scrollStarted;
    private double _startOffset;
    private double _targetOffset;
    private double _durationMs;

    public SmoothScrollViewer()
    {
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) StopScrolling();
        };
        Unloaded += (_, _) => StopScrolling();
    }

    internal void SmoothScrollToVerticalOffset(double offset)
    {
        double target = Math.Clamp(offset, 0, ScrollableHeight);
        if (!PageTitle.TransitionsEnabled || !IsVisible)
        {
            StopScrolling();
            ScrollToVerticalOffset(target);
            return;
        }

        if (_isScrolling && Math.Abs(target - _targetOffset) < OffsetTolerance) return;

        _startOffset = VerticalOffset;
        _targetOffset = target;
        if (Math.Abs(target - _startOffset) < OffsetTolerance)
        {
            StopScrolling();
            ScrollToVerticalOffset(target);
            return;
        }

        _scrollStarted = Stopwatch.GetTimestamp();
        _durationMs = Math.Clamp(155 + Math.Abs(target - _startOffset) * 0.19, 170, 300);
        if (_isScrolling) return;

        _isScrolling = true;
        CompositionTarget.Rendering += OnRendering;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        int lines = SystemParameters.WheelScrollLines;
        if (e.Handled || e.Delta == 0 || lines == 0) return;

        double notchHeight = lines < 0 ? ViewportHeight : lines * LineHeight;
        e.Handled = TryScrollBy(-e.Delta / WheelDeltaPerNotch * notchHeight);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Handled) return;
        if (Keyboard.Modifiers != ModifierKeys.None || TemplatedParent is ItemsControl)
        {
            base.OnKeyDown(e);
            return;
        }

        double delta = e.Key switch
        {
            Key.Up => -LineHeight,
            Key.Down => LineHeight,
            Key.PageUp => -ViewportHeight,
            Key.PageDown => ViewportHeight,
            Key.Home => -ExtentHeight,
            Key.End => ExtentHeight,
            _ => 0
        };
        if (delta == 0) base.OnKeyDown(e);
        else e.Handled = TryScrollBy(delta);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        for (var element = e.OriginalSource as Visual; element is not null && element != this;
             element = VisualTreeHelper.GetParent(element) as Visual)
        {
            if (element is ScrollBar)
            {
                StopScrolling();
                break;
            }
        }

        base.OnPreviewMouseDown(e);
    }

    private bool TryScrollBy(double delta)
    {
        double current = VerticalOffset;
        // Accumulate wheel input in the same direction. Reverse from the visible position.
        double origin = _isScrolling && Math.Sign(_targetOffset - current) == Math.Sign(delta)
            ? _targetOffset : current;
        double target = Math.Clamp(origin + delta, 0, ScrollableHeight);
        if (target == origin) return false;

        SmoothScrollToVerticalOffset(target);
        return true;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        double target = Math.Clamp(_targetOffset, 0, ScrollableHeight);
        double progress = PageTitle.TransitionsEnabled
            ? Math.Min(1, Stopwatch.GetElapsedTime(_scrollStarted).TotalMilliseconds / _durationMs)
            : 1;
        double remaining = 1 - progress;
        double eased = 1 - remaining * remaining * remaining;
        ScrollToVerticalOffset(Math.Clamp(_startOffset + (target - _startOffset) * eased, 0, ScrollableHeight));
        if (progress >= 1) StopScrolling();
    }

    private void StopScrolling()
    {
        if (!_isScrolling) return;
        _isScrolling = false;
        CompositionTarget.Rendering -= OnRendering;
    }
}

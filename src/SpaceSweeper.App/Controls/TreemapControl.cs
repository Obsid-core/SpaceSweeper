using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SpaceSweeper.App.Themes;
using SpaceSweeper.Core.Models;
using SpaceSweeper.Core.Util;

namespace SpaceSweeper.App.Controls;

/// <summary>Плиточная карта занятого места: площадь прямоугольника пропорциональна размеру папки.</summary>
public sealed class TreemapControl : FrameworkElement
{
    private readonly List<(Rect Rect, SpaceNode Node)> _cells = new();
    private SpaceNode? _hovered;
    private DrawingGroup? _mapLayer;
    private SpaceNode? _drawnRoot;
    private DrawingGroup? _zoomLayer;
    private (SpaceNode Root, DrawingGroup Map, Rect SelectedCell)? _zoomFrom;

    public static readonly DependencyProperty OpenFolderCommandProperty = DependencyProperty.Register(
        nameof(OpenFolderCommand), typeof(ICommand), typeof(TreemapControl));

    public ICommand? OpenFolderCommand
    {
        get => (ICommand?)GetValue(OpenFolderCommandProperty);
        set => SetValue(OpenFolderCommandProperty, value);
    }

    private static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        "TrackBrush", typeof(Brush), typeof(TreemapControl),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty PlaceholderBrushProperty = DependencyProperty.Register(
        "PlaceholderBrush", typeof(Brush), typeof(TreemapControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty HighlightBrushProperty = DependencyProperty.Register(
        "HighlightBrush", typeof(Brush), typeof(TreemapControl),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RootProperty = DependencyProperty.Register(
        nameof(Root), typeof(SpaceNode), typeof(TreemapControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootChanged));

    public SpaceNode? Root
    {
        get => (SpaceNode?)GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    /// <summary>Сколько прямоугольников нарисовано при последней отрисовке (для самопроверки).</summary>
    public int CellCount => _cells.Count;

    /// <summary>Сколько подписей нарисовано при последней отрисовке (U-04, для самопроверки).</summary>
    public int LabelCount { get; private set; }

    /// <summary>Худший контраст подписи среди нарисованных при последней отрисовке (U-04).</summary>
    public double MinLabelContrast { get; private set; }

    /// <summary>S-03: во время анализа карта должна говорить «идёт работа», а не «данных нет».</summary>
    public static readonly DependencyProperty IsScanningProperty = DependencyProperty.Register(
        nameof(IsScanning), typeof(bool), typeof(TreemapControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsScanning
    {
        get => (bool)GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    private static void OnRootChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (TreemapControl)d;
        control._zoomFrom = null;
        control._zoomLayer = null;
        if (PageTitle.TransitionsEnabled && e.OldValue is SpaceNode oldRoot && e.NewValue is SpaceNode newRoot &&
            ReferenceEquals(control._drawnRoot, oldRoot) && control._mapLayer is { } map &&
            !ReferenceEquals(oldRoot, newRoot))
        {
            Rect selectedCell = control._cells.FirstOrDefault(cell => ReferenceEquals(cell.Node, newRoot)).Rect;
            control._zoomFrom = (oldRoot, map, selectedCell);
        }
        control._hovered = null;
        control.Cursor = Cursors.Arrow;
        control.ToolTip = null;
        control.InvalidateVisual();
    }

    public TreemapControl()
    {
        SetResourceReference(TrackBrushProperty, "TrackBrush");
        SetResourceReference(PlaceholderBrushProperty, "TextMutedBrush");
        SetResourceReference(HighlightBrushProperty, "FocusRingBrush");
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnCellClick;
        MouseLeave += (_, _) =>
        {
            if (_hovered is null) return;
            _hovered = null;
            Cursor = Cursors.Arrow;
            ToolTip = null;
            InvalidateVisual();
        };
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_zoomLayer is not null) return;
        SelectCell(FindCell(e.GetPosition(this)));
    }

    private SpaceNode? FindCell(Point position) => _cells.FirstOrDefault(cell => cell.Rect.Contains(position)).Node;

    private void SelectCell(SpaceNode? hit)
    {
        if (ReferenceEquals(hit, _hovered)) return;
        _hovered = hit;
        bool canOpen = hit is not null && OpenFolderCommand?.CanExecute(hit) == true;
        Cursor = canOpen ? Cursors.Hand : Cursors.Arrow;

        if (hit is not null)
        {
            ToolTip = $"{hit.ProductName ?? hit.Name}\n{Format.Bytes(hit.Size)}\n{hit.Path}" +
                      (canOpen ? "\nЩёлкните, чтобы открыть папку на карте" : string.Empty);
            ToolTipService.SetShowDuration(this, 20000);
        }
        else
        {
            ToolTip = null;
        }

        InvalidateVisual();
    }

    private void OnCellClick(object sender, MouseButtonEventArgs e)
    {
        if (_zoomLayer is not null || FindCell(e.GetPosition(this)) is not { } node ||
            OpenFolderCommand?.CanExecute(node) != true) return;
        Focus();
        OpenFolderCommand.Execute(node);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_zoomLayer is not null || OpenFolderCommand is not { } open) return;
        if (e.Key == Key.Enter && _hovered is { } node && open.CanExecute(node))
        {
            open.Execute(node);
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Left or Key.Up or Key.Right or Key.Down)) return;
        var folders = _cells.Select(cell => cell.Node).Where(node => open.CanExecute(node)).ToList();
        if (folders.Count == 0) return;
        int index = folders.IndexOf(_hovered!);
        bool forward = e.Key is Key.Right or Key.Down;
        if (index < 0 && !forward) index = 0;
        SelectCell(folders[(index + (forward ? 1 : -1) + folders.Count) % folders.Count]);
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        _cells.Clear();
        LabelCount = 0;
        MinLabelContrast = double.MaxValue;

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1 || height <= 1) return;

        var viewport = new Rect(0, 0, width, height);
        var next = new DrawingGroup();
        using (DrawingContext map = next.Open()) DrawMap(map, viewport);
        _mapLayer = next;
        _drawnRoot = Root;

        dc.PushClip(new RectangleGeometry(viewport, 8, 8));
        if (_zoomFrom is { } previous && Root is { } newRoot)
        {
            _zoomFrom = null;
            if (previous.SelectedCell.Width > 0 && previous.SelectedCell.Height > 0)
            {
                dc.DrawDrawing(previous.Map);
                dc.DrawDrawing(AnimateMap(next, previous.SelectedCell, viewport, opening: true));
            }
            else
            {
                dc.DrawDrawing(next);
                Rect container = _cells.FirstOrDefault(cell => cell.Node.IsDirectory &&
                    Paths.IsUnder(previous.Root.Path, cell.Node.Path)).Rect;
                if (container.Width > 0 && container.Height > 0)
                    dc.DrawDrawing(AnimateMap(previous.Map, container, viewport, opening: false));
            }
        }
        else dc.DrawDrawing(next);
        dc.Pop();
    }

    private DrawingGroup AnimateMap(DrawingGroup map, Rect cell, Rect viewport, bool opening)
    {
        var scale = new ScaleTransform();
        var offset = new TranslateTransform();
        var transforms = new TransformGroup();
        transforms.Children.Add(scale);
        transforms.Children.Add(offset);
        var layer = new DrawingGroup { Transform = transforms };
        layer.Children.Add(map);
        _zoomLayer = layer;

        double fromOpacity = opening ? 0.28 : 1;
        double toOpacity = opening ? 1 : 0;
        var fade = new DoubleAnimation(fromOpacity, toOpacity, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_zoomLayer, layer)) return;
            _zoomLayer = null;
            InvalidateVisual();
        };
        layer.BeginAnimation(DrawingGroup.OpacityProperty, fade);
        Animate(scale, ScaleTransform.ScaleXProperty, cell.Width / viewport.Width, 1);
        Animate(scale, ScaleTransform.ScaleYProperty, cell.Height / viewport.Height, 1);
        Animate(offset, TranslateTransform.XProperty, cell.X, 0);
        Animate(offset, TranslateTransform.YProperty, cell.Y, 0);
        return layer;

        void Animate(Animatable target, DependencyProperty property, double compact, double expanded) =>
            target.BeginAnimation(property, new DoubleAnimation(opening ? compact : expanded,
                opening ? expanded : compact, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void DrawMap(DrawingContext dc, Rect viewport)
    {
        double width = viewport.Width;
        double height = viewport.Height;
        dc.DrawRoundedRectangle((Brush)GetValue(TrackBrushProperty), null, viewport, 8, 8);

        SpaceNode? root = Root;
        if (root is null || root.Size <= 0)
        {
            DrawPlaceholder(dc, width, height,
                IsScanning ? "Идёт анализ диска…" : "Нет данных — запустите сканирование");
            return;
        }

        List<SpaceNode> children = root.Children
            .Where(c => c.Size > 0)
            .OrderByDescending(c => c.Size)
            .Take(24)
            .ToList();

        if (children.Count == 0)
        {
            DrawPlaceholder(dc, width, height, "В папке нет элементов с ненулевым размером");
            return;
        }

        // Простой алгоритм нарезки: делим оставшееся пространство по самой крупной доле.
        Layout(dc, children, new Rect(1, 1, width - 2, height - 2), 0);
    }

    private void Layout(DrawingContext dc, List<SpaceNode> nodes, Rect area, int depth)
    {
        if (nodes.Count == 0 || area.Width < 4 || area.Height < 4) return;

        long total = nodes.Sum(n => n.Size);
        if (total <= 0) return;

        // Для больших площадей показываем вложенные папки второго уровня.
        SpaceNode first = nodes[0];
        double firstFraction = (double)first.Size / total;
        bool horizontal = area.Width >= area.Height;

        if (nodes.Count == 1)
        {
            DrawCell(dc, area, first, depth);
            return;
        }

        if (firstFraction > 0.6)
        {
            // Крупный элемент занимает полосу, остальное — оставшуюся часть.
            Rect head, tail;
            if (horizontal)
            {
                double headWidth = area.Width * Math.Min(0.92, firstFraction + 0.08);
                head = new Rect(area.X, area.Y, headWidth, area.Height);
                tail = new Rect(area.X + headWidth, area.Y, area.Width - headWidth, area.Height);
            }
            else
            {
                double headHeight = area.Height * Math.Min(0.92, firstFraction + 0.08);
                head = new Rect(area.X, area.Y, area.Width, headHeight);
                tail = new Rect(area.X, area.Y + headHeight, area.Width, area.Height - headHeight);
            }

            DrawCell(dc, head, first, depth);
            Layout(dc, nodes.Skip(1).ToList(), tail, depth + 1);
            return;
        }

        // Иначе делим по порядку: половина крупных — в одну сторону, остальные — в другую.
        int split = Math.Max(1, nodes.Count / 2);
        List<SpaceNode> groupA = nodes.Take(split).ToList();
        List<SpaceNode> groupB = nodes.Skip(split).ToList();

        long totalA = groupA.Sum(n => n.Size);
        double fractionA = (double)totalA / total;

        Rect rectA, rectB;
        if (horizontal)
        {
            double w = area.Width * fractionA;
            rectA = new Rect(area.X, area.Y, w, area.Height);
            rectB = new Rect(area.X + w, area.Y, area.Width - w, area.Height);
        }
        else
        {
            double h = area.Height * fractionA;
            rectA = new Rect(area.X, area.Y, area.Width, h);
            rectB = new Rect(area.X, area.Y + h, area.Width, area.Height - h);
        }

        if (groupA.Count == 1) DrawCell(dc, rectA, groupA[0], depth);
        else Layout(dc, groupA, rectA, depth + 1);

        if (groupB.Count == 0) return;
        if (groupB.Count == 1) DrawCell(dc, rectB, groupB[0], depth);
        else Layout(dc, groupB, rectB, depth + 1);
    }

    private void DrawCell(DrawingContext dc, Rect rect, SpaceNode node, int depth)
    {
        if (rect.Width < 3 || rect.Height < 3) return;

        var inner = new Rect(rect.X + 1, rect.Y + 1, Math.Max(1, rect.Width - 2), Math.Max(1, rect.Height - 2));
        Color fill = CategoryFill(node.Category, depth);
        bool isHovered = ReferenceEquals(node, _hovered);

        var brush = new SolidColorBrush(fill);
        // U-04: подсветка наведения — рамка, а не осветление заливки (Lighten(0.25) ронял контраст
        // подписи: у #8B5CF6 наведение давало 2.85:1).
        Pen pen = isHovered
            ? new Pen((Brush)GetValue(HighlightBrushProperty), 2)
            : new Pen(new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), 1);
        dc.DrawRectangle(brush, pen, inner);

        _cells.Add((inner, node));

        if (inner.Width > 64 && inner.Height > 30 && depth < 6)
        {
            Color labelColor = LabelColor(fill);
            var text = new FormattedText(
                ShortName(node),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                11,
                new SolidColorBrush(labelColor),
                VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = Math.Max(10, inner.Width - 8),
                MaxTextHeight = Math.Max(10, inner.Height - 6),
                Trimming = TextTrimming.CharacterEllipsis,
                MaxLineCount = 2
            };

            dc.DrawText(text, new Point(inner.X + 4, inner.Y + 3));

            LabelCount++;
            double labelContrast = ContrastRatio(labelColor, fill);
            if (labelContrast < MinLabelContrast) MinLabelContrast = labelContrast;
        }
    }

    private static string ShortName(SpaceNode node)
    {
        string name = node.ProductName ?? node.Name;
        if (name.Length > 26) name = name.Substring(0, 24) + "…";
        return name + "\n" + Format.Bytes(node.Size);
    }

    private void DrawPlaceholder(DrawingContext dc, double width, double height, string message)
    {
        var text = new FormattedText(message, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 12,
            (Brush)GetValue(PlaceholderBrushProperty),
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, width - 18),
            TextAlignment = TextAlignment.Center
        };

        dc.DrawText(text, new Point(9, (height - text.Height) / 2));
    }

    /// <summary>Цвет подписи на плитке: чёрный или белый — что даёт больший контраст (U-04).</summary>
    private static readonly Color LabelDark = Colors.Black;
    private static readonly Color LabelLight = Colors.White;

    /// <summary>Базовый цвет категории на карте до корректировки по глубине.</summary>
    public static Color BaseFill(SpaceCategory category) => CategoryPalette.GetColor(category);

    /// <summary>Цвет подписи, читаемый на этой заливке (U-04).</summary>
    public static Color LabelColor(Color fill) =>
        ContrastRatio(LabelLight, fill) >= ContrastRatio(LabelDark, fill) ? LabelLight : LabelDark;

    /// <summary>
    /// Заливка ячейки: с глубиной цвет уходит в ту сторону, которая контраст подписи УЛУЧШАЕТ
    /// (раньше затемнялось всегда, из-за чего на верхних уровнях подпись местами падала до 1.92:1).
    /// </summary>
    public static Color CategoryFill(SpaceCategory category, int depth)
    {
        Color baseColor = BaseFill(category);
        double factor = Math.Min(0.18, depth * 0.03);
        if (factor <= 0) return baseColor;
        return LabelColor(baseColor) == LabelDark ? Lighten(baseColor, factor) : Darken(baseColor, factor);
    }

    /// <summary>Проверка палитры подписей для самопроверки: категория × глубина 0..6 (U-04).</summary>
    public static List<string> PaletteChecks()
    {
        var lines = new List<string>();
        foreach (SpaceCategory category in Enum.GetValues<SpaceCategory>())
        {
            double worst = double.MaxValue;
            string worstWhere = "";
            for (int depth = 0; depth <= 6; depth++)
            {
                Color fill = CategoryFill(category, depth);
                double ratio = ContrastRatio(LabelColor(fill), fill);
                if (ratio < worst)
                {
                    worst = ratio;
                    worstWhere = $"глубина {depth}";
                }
            }

            Color baseColor = BaseFill(category);
            Color label = LabelColor(baseColor);
            string labelName = label == LabelLight ? "белая" : "тёмная";
            lines.Add($"{category}: заливка #{baseColor.R:X2}{baseColor.G:X2}{baseColor.B:X2}, " +
                      $"подпись {labelName}, минимум {worst:0.00}:1 ({worstWhere})");
        }

        return lines;
    }

    /// <summary>Контраст по WCAG 2.x (используется самопроверкой и тестами).</summary>
    public static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        if (la < lb) (la, lb) = (lb, la);
        return (la + 0.05) / (lb + 0.05);
    }

    private static double RelativeLuminance(Color color) => 0.2126 * Channel(color.R) +
                                                            0.7152 * Channel(color.G) +
                                                            0.0722 * Channel(color.B);

    private static double Channel(byte value)
    {
        double c = value / 255.0;
        return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private static Color Darken(Color color, double amount) => Color.FromRgb(
        (byte)(color.R * (1 - amount)),
        (byte)(color.G * (1 - amount)),
        (byte)(color.B * (1 - amount)));

    private static Color Lighten(Color color, double amount) => Color.FromRgb(
        (byte)Math.Min(255, color.R + (255 - color.R) * amount),
        (byte)Math.Min(255, color.G + (255 - color.G) * amount),
        (byte)Math.Min(255, color.B + (255 - color.B) * amount));
}

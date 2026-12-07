using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PressViewer.Models;
using PressViewer.Services;
using Application = System.Windows.Application;
using Border = System.Windows.Controls.Border;
using Canvas = System.Windows.Controls.Canvas;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Line = System.Windows.Shapes.Line;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;
using Thickness = System.Windows.Thickness;
using UserControl = System.Windows.Controls.UserControl;

namespace PressViewer.Views;

/// <summary>
/// 当月每日使用时长柱状图：胶囊柱、统一主题色，悬停显示当天数值。
/// 纵轴刻度沿用折线图那套「取好看的步长」做法。
/// </summary>
public partial class UsageBarChartView : UserControl
{
    private const double PadLeft = 42;
    private const double PadRight = 16;
    private const double PadTop = 18;
    private const double PadBottom = 24;

    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(
        nameof(Bars),
        typeof(IEnumerable),
        typeof(UsageBarChartView),
        new PropertyMetadata(null, OnBarsChanged)
    );

    public IEnumerable? Bars
    {
        get => (IEnumerable?)GetValue(BarsProperty);
        set => SetValue(BarsProperty, value);
    }

    private readonly List<UsageBarItem> _items = new();
    private readonly List<Rectangle> _shapes = new();
    private Border? _tip;
    private int _hoverIndex = -1;

    public UsageBarChartView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            ThemeService.Changed += Redraw;
            Redraw();
        };
        Unloaded += (_, _) => ThemeService.Changed -= Redraw;
        MouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
    }

    private static void OnBarsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((UsageBarChartView)d).Redraw();

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_items.Count == 0 || ActualWidth <= 0)
            return;

        double plotW = Math.Max(1, ActualWidth - PadLeft - PadRight);
        double slot = plotW / _items.Count;
        var pos = e.GetPosition(Root);
        int index = -1;
        if (pos.X >= PadLeft && pos.X <= PadLeft + plotW)
            index = Math.Min(_items.Count - 1, Math.Max(0, (int)((pos.X - PadLeft) / slot)));

        if (index == _hoverIndex)
            return;

        _hoverIndex = index;
        UpdateHover();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (_hoverIndex < 0)
            return;
        _hoverIndex = -1;
        UpdateHover();
    }

    /// <summary>只改柱子的填充与提示位置，不重建整张图。</summary>
    private void UpdateHover()
    {
        var accent = new SolidColorBrush(ThemeService.Accent);
        accent.Freeze();
        var deep = new SolidColorBrush(ThemeService.Deep);
        deep.Freeze();

        for (int i = 0; i < _shapes.Count; i++)
            _shapes[i].Fill = i == _hoverIndex ? deep : accent;

        if (_tip is null || _hoverIndex < 0 || _hoverIndex >= _items.Count)
        {
            if (_tip is not null)
                _tip.Visibility = Visibility.Collapsed;
            return;
        }

        var item = _items[_hoverIndex];
        if (_tipText is null)
            return;

        _tipText.Text = item.ToolTip;
        _tip.Visibility = Visibility.Visible;
        _tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _tip.DesiredSize;

        double plotW = Math.Max(1, ActualWidth - PadLeft - PadRight);
        double plotH = Math.Max(1, ActualHeight - PadTop - PadBottom);
        double slot = plotW / _items.Count;
        double cx = PadLeft + slot * _hoverIndex + slot / 2;
        double top = PadTop + plotH - Math.Min(1.0, item.Seconds / (double)_maxSeconds) * plotH;

        double x = Math.Clamp(cx - size.Width / 2, 0, Math.Max(0, ActualWidth - size.Width));
        double y = top - size.Height - 8;
        if (y < 0)
            y = top + 8;
        Canvas.SetLeft(_tip, x);
        Canvas.SetTop(_tip, y);
    }

    private long _maxSeconds = 1;

    private TextBlock? _tipText;

    private void Redraw()
    {
        if (Root is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        Root.Children.Clear();
        _items.Clear();
        _shapes.Clear();
        _tip = null;
        _tipText = null;
        _hoverIndex = -1;

        if (Bars is not null)
            foreach (var item in Bars.OfType<UsageBarItem>())
                _items.Add(item);

        double plotW = Math.Max(1, ActualWidth - PadLeft - PadRight);
        double plotH = Math.Max(1, ActualHeight - PadTop - PadBottom);

        var muted = ThemeService.MutedInk;
        var hair = ThemeService.Blend(ThemeService.MutedInk, ThemeService.Surface, 0.72);

        long peak = 0;
        foreach (var item in _items)
            if (item.Seconds > peak)
                peak = item.Seconds;

        var (maxSeconds, stepHours) = NiceAxis(peak);
        _maxSeconds = Math.Max(1, maxSeconds);

        // 纵向网格与刻度
        int ticks = Math.Max(1, (int)(maxSeconds / (stepHours * 3600L)));
        for (int i = 0; i <= ticks; i++)
        {
            double ratio = i / (double)ticks;
            double y = PadTop + plotH - plotH * ratio;
            var line = new Line
            {
                X1 = PadLeft,
                X2 = PadLeft + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = new SolidColorBrush(hair),
                StrokeThickness = 1,
            };
            Root.Children.Add(line);

            var label = new TextBlock
            {
                Text = i == 0 ? "0" : $"{i * stepHours}h",
                FontSize = 10,
                Foreground = new SolidColorBrush(muted),
                TextAlignment = TextAlignment.Right,
                Width = PadLeft - 10,
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 8);
            Root.Children.Add(label);
        }

        if (_items.Count == 0)
            return;

        double slot = plotW / _items.Count;
        double barW = Math.Clamp(slot * 0.56, 4, 20);
        double radius = barW / 2;

        var accent = new SolidColorBrush(ThemeService.Accent);
        accent.Freeze();

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            double cx = PadLeft + slot * i + slot / 2;

            if (item.Seconds <= 0)
            {
                // 没记录的日子留一个很矮的底座，方便看出这一天是空的
                var stub = new Rectangle
                {
                    Width = barW,
                    Height = 2,
                    RadiusX = 1,
                    RadiusY = 1,
                    Fill = new SolidColorBrush(ThemeService.Blend(ThemeService.MutedInk, ThemeService.Surface, 0.78)),
                };
                Canvas.SetLeft(stub, cx - barW / 2);
                Canvas.SetTop(stub, PadTop + plotH - 2);
                Root.Children.Add(stub);
                continue;
            }

            double h = Math.Max(3, plotH * (item.Seconds / (double)_maxSeconds));
            var bar = new Rectangle
            {
                Width = barW,
                Height = h,
                RadiusX = radius,
                RadiusY = radius,
                Fill = accent,
            };
            Canvas.SetLeft(bar, cx - barW / 2);
            Canvas.SetTop(bar, PadTop + plotH - h);
            Root.Children.Add(bar);
            _shapes.Add(bar);
        }

        // X 轴：日号
        int stride = Math.Max(1, (int)Math.Ceiling(_items.Count / 8.0));
        for (int i = 0; i < _items.Count; i += stride)
        {
            var tb = new TextBlock
            {
                Text = _items[i].Day.ToString(),
                FontSize = 10,
                Foreground = new SolidColorBrush(muted),
            };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double cx = PadLeft + slot * i + slot / 2;
            Canvas.SetLeft(tb, cx - tb.DesiredSize.Width / 2);
            Canvas.SetTop(tb, PadTop + plotH + 6);
            Root.Children.Add(tb);
        }

        // 悬停提示（默认隐藏）
        _tipText = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Res("InkColor", Colors.White)),
        };
        _tip = new Border
        {
            Padding = new Thickness(9, 6, 9, 6),
            Background = new SolidColorBrush(Res("CardColor", ThemeService.Surface)),
            BorderBrush = new SolidColorBrush(Res("CardBorderColor", hair)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = _tipText,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        Root.Children.Add(_tip);
    }

    private static Color Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) is Color color ? color : fallback;

    /// <summary>纵轴用整小时刻度：步长 1/2/3/4/6 小时，上限向上取整。</summary>
    private static (long Seconds, int StepHours) NiceAxis(long peakSeconds)
    {
        double hours = peakSeconds / 3600.0;
        int step = hours <= 3 ? 1 : hours <= 6 ? 2 : hours <= 12 ? 3 : hours <= 18 ? 4 : 6;
        long top = (long)(Math.Ceiling(hours / step) * step);
        if (top < step)
            top = step;
        return (top * 3600, step);
    }
}

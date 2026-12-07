using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PressViewer.Services;
using PressViewer.ViewModels;
using Point = System.Windows.Point;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using UserControl = System.Windows.Controls.UserControl;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;

namespace PressViewer.Views;

/// <summary>
/// 按键趋势折线图：网格 + 多色折线 + 鼠标悬浮竖线与数值浮窗。
/// 完全自绘，跟随主题色，不依赖任何图表库。
/// </summary>
public partial class TrendChartView : UserControl
{
    private const double PadLeft = 54;
    private const double PadRight = 18;
    private const double PadTop = 12;
    private const double PadBottom = 28;

    private readonly Dictionary<TrendSeries, List<Point>> _points = new();

    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series),
        typeof(IEnumerable<TrendSeries>),
        typeof(TrendChartView),
        new PropertyMetadata(null, OnSeriesChanged)
    );

    public IEnumerable<TrendSeries>? Series
    {
        get => (IEnumerable<TrendSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public static readonly DependencyProperty LabelsProperty = DependencyProperty.Register(
        nameof(Labels),
        typeof(IEnumerable<string>),
        typeof(TrendChartView),
        new PropertyMetadata(null, OnLabelsChanged)
    );

    public IEnumerable<string>? Labels
    {
        get => (IEnumerable<string>?)GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public static readonly DependencyProperty IsHourlyProperty = DependencyProperty.Register(
        nameof(IsHourly),
        typeof(bool),
        typeof(TrendChartView),
        new PropertyMetadata(true, OnVisualChanged)
    );

    public bool IsHourly
    {
        get => (bool)GetValue(IsHourlyProperty);
        set => SetValue(IsHourlyProperty, value);
    }

    /// <summary>true 时画从范围起点累加的次数，false 画每格新增。</summary>
    public static readonly DependencyProperty IsCumulativeProperty = DependencyProperty.Register(
        nameof(IsCumulative),
        typeof(bool),
        typeof(TrendChartView),
        new PropertyMetadata(false, OnVisualChanged)
    );

    public bool IsCumulative
    {
        get => (bool)GetValue(IsCumulativeProperty);
        set => SetValue(IsCumulativeProperty, value);
    }

    /// <summary>空数据时的提示语。</summary>
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText),
        typeof(string),
        typeof(TrendChartView),
        new PropertyMetadata("这段时间还没有记录", OnVisualChanged)
    );

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    private readonly List<string> _labels = new();
    private readonly List<TrendSeries> _series = new();
    private int _hoverIndex = -1;
    private Canvas? _overlay;
    private Line? _hoverLine;

    public TrendChartView()
    {
        InitializeComponent();
        Loaded += (_, _) => Redraw();
        SizeChanged += (_, _) => Redraw();
        ThemeService.Changed += Redraw;

        MouseMove += OnMouseMove;
        MouseLeave += (_, _) =>
        {
            _hoverIndex = -1;
            Redraw();
        };
    }

    private static void OnSeriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (TrendChartView)d;
        view.Detach(e.OldValue as INotifyCollectionChanged);
        view.Attach(e.NewValue as INotifyCollectionChanged);
        view.Redraw();
    }

    private static void OnLabelsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (TrendChartView)d;
        view.DetachLabels(e.OldValue as INotifyCollectionChanged);
        view.AttachLabels(e.NewValue as INotifyCollectionChanged);
        view.Redraw();
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((TrendChartView)d).Redraw();

    private void Attach(INotifyCollectionChanged? source)
    {
        if (source is not null)
            source.CollectionChanged += OnSeriesCollectionChanged;
    }

    private void Detach(INotifyCollectionChanged? source)
    {
        if (source is not null)
            source.CollectionChanged -= OnSeriesCollectionChanged;
    }

    private void OnSeriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Redraw();

    private void AttachLabels(INotifyCollectionChanged? source)
    {
        if (source is not null)
            source.CollectionChanged += OnSeriesCollectionChanged;
    }

    private void DetachLabels(INotifyCollectionChanged? source)
    {
        if (source is not null)
            source.CollectionChanged -= OnSeriesCollectionChanged;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_series.Count == 0 || _labels.Count == 0)
            return;

        double width = ActualWidth - PadLeft - PadRight;
        if (width <= 0)
            return;

        var pos = e.GetPosition(Root);
        if (pos.X < PadLeft - 6 || pos.X > PadLeft + width + 6)
        {
            if (_hoverIndex >= 0)
            {
                _hoverIndex = -1;
                Redraw();
            }
            return;
        }

        int count = _labels.Count;
        double step = count > 1 ? width / (count - 1) : width;
        int index =
            count > 1 ? (int)Math.Round((pos.X - PadLeft) / step) : 0;
        index = Math.Clamp(index, 0, count - 1);

        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            Redraw();
        }
    }

    private void Redraw()
    {
        if (Root is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        Root.Children.Clear();
        _points.Clear();
        _overlay = null;
        _hoverLine = null;

        _labels.Clear();
        if (Labels is not null)
            _labels.AddRange(Labels);

        _series.Clear();
        if (Series is not null)
            _series.AddRange(Series);

        double plotW = Math.Max(1, ActualWidth - PadLeft - PadRight);
        double plotH = Math.Max(1, ActualHeight - PadTop - PadBottom);
        var muted = ThemeService.MutedInk;
        var hair = ThemeService.Blend(ThemeService.MutedInk, ThemeService.Surface, 0.72);

        int count = _labels.Count;
        double step = count > 1 ? plotW / (count - 1) : plotW;

        int peak = 0;
        foreach (var s in _series)
        {
            foreach (var v in PickValues(s))
            {
                if (v.HasValue && v.Value > peak)
                    peak = v.Value;
            }
        }

        // 纵轴上限留余量、刻度取「好看」的步长
        var (maxValue, tickStep) = NiceAxis(peak);

        // Y 轴：按步长画水平网格线 + 刻度
        int ticks = Math.Max(1, maxValue / tickStep);
        for (int i = 0; i <= ticks; i++)
        {
            double ratio = i / (double)ticks;
            double y = PadTop + plotH - plotH * ratio;
            AddLine(PadLeft, y, PadLeft + plotW, y, hair, 1, null);

            var label = new TextBlock
            {
                Text = NumberFormatService.Format(i * tickStep),
                FontSize = 10,
                Foreground = new SolidColorBrush(muted),
                TextAlignment = TextAlignment.Right,
                Width = PadLeft - 10,
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 8);
            Root.Children.Add(label);
        }

        // X 轴刻度
        if (count > 0)
        {
            int stride = IsHourly
                ? (count <= 24 ? 3 : Math.Max(3, (int)Math.Ceiling(count / 36.0) * 3))
                : Math.Max(1, (int)Math.Ceiling(count / 8.0));
            for (int i = 0; i < count; i += stride)
            {
                var tb = new TextBlock
                {
                    Text = _labels[i],
                    FontSize = 10,
                    Foreground = new SolidColorBrush(muted),
                };
                tb.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                double x = count > 1 ? PadLeft + step * i : PadLeft + plotW / 2;
                Canvas.SetLeft(tb, x - tb.DesiredSize.Width / 2);
                Canvas.SetTop(tb, PadTop + plotH + 7);
                Root.Children.Add(tb);
            }
        }

        if (_series.Count == 0 || count == 0)
        {
            var empty = new TextBlock
            {
                Text = EmptyText,
                FontSize = 13,
                Foreground = new SolidColorBrush(muted),
            };
            empty.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(empty, (ActualWidth - empty.DesiredSize.Width) / 2);
            Canvas.SetTop(empty, PadTop + plotH / 2 - empty.DesiredSize.Height / 2);
            Root.Children.Add(empty);
            return;
        }

        // 折线（null 处断开）
        for (int si = 0; si < _series.Count; si++)
        {
            var series = _series[si];
            var brush = new SolidColorBrush(series.Color);
            var picked = PickValues(series);
            var points = new List<Point>(count);
            for (int i = 0; i < count && i < picked.Length; i++)
            {
                var v = picked[i];
                if (!v.HasValue)
                {
                    points.Add(new Point(double.NaN, double.NaN));
                    continue;
                }

                double x = count > 1 ? PadLeft + step * i : PadLeft + plotW / 2;
                double y = PadTop + plotH - plotH * (v.Value / (double)maxValue);
                points.Add(new Point(x, y));
            }

            _points[series] = points;

            var segment = new Polyline
            {
                Stroke = brush,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };

            foreach (var p in points)
            {
                if (double.IsNaN(p.X))
                {
                    if (segment.Points.Count > 0)
                    {
                        Root.Children.Add(segment);
                        segment = new Polyline
                        {
                            Stroke = brush,
                            StrokeThickness = 2,
                            StrokeLineJoin = PenLineJoin.Round,
                            StrokeStartLineCap = PenLineCap.Round,
                            StrokeEndLineCap = PenLineCap.Round,
                            IsHitTestVisible = false,
                        };
                    }
                    continue;
                }

                segment.Points.Add(p);
            }

            if (segment.Points.Count > 0)
                Root.Children.Add(segment);

            // 数据点：桶不多时画出来，让单点也能看见
            if (count <= 32)
            {
                foreach (var p in points)
                {
                    if (double.IsNaN(p.X))
                        continue;
                    var dot = new Ellipse
                    {
                        Width = 5,
                        Height = 5,
                        Fill = brush,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(dot, p.X - 2.5);
                    Canvas.SetTop(dot, p.Y - 2.5);
                    Root.Children.Add(dot);
                }
            }
        }

        // 悬浮：竖线 + 各线在该点的高亮 + 数值浮窗
        if (_hoverIndex >= 0 && _hoverIndex < count)
        {
            double hx = count > 1 ? PadLeft + step * _hoverIndex : PadLeft + plotW / 2;
            var line = new Line
            {
                X1 = hx,
                Y1 = PadTop,
                X2 = hx,
                Y2 = PadTop + plotH,
                Stroke = new SolidColorBrush(
                    ThemeService.Blend(ThemeService.MutedInk, ThemeService.Surface, 0.45)
                ),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 3, 3 },
                IsHitTestVisible = false,
            };
            Root.Children.Add(line);
            _hoverLine = line;

            var rows = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
            rows.Children.Add(
                new TextBlock
                {
                    // 按小时的桶覆盖 [h:00, h+1:00)，直接写区间更好读
                    Text = IsHourly ? HourRange(_labels[_hoverIndex]) : _labels[_hoverIndex],
                    FontSize = 11,
                    Foreground = new SolidColorBrush(ThemeService.MutedInk),
                    Margin = new Thickness(0, 0, 0, 4),
                }
            );

            foreach (var series in _series)
            {
                var picked = PickValues(series);
                if (_hoverIndex >= picked.Length)
                    continue;
                var v = picked[_hoverIndex];
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 1, 0, 1),
                };
                row.Children.Add(
                    new Border
                    {
                        Width = 8,
                        Height = 8,
                        CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(series.Color),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0),
                    }
                );
                row.Children.Add(
                    new TextBlock
                    {
                        Text = series.Label,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(ThemeService.MutedInk),
                        MaxWidth = 120,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    }
                );
                row.Children.Add(
                    new TextBlock
                    {
                        Text = v.HasValue ? NumberFormatService.Format(v.Value) + " 次" : "—",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(ThemeService.HeatText(ThemeService.Surface)),
                        Margin = new Thickness(8, 0, 0, 0),
                    }
                );
                rows.Children.Add(row);

                if (v.HasValue)
                {
                    double y = PadTop + plotH - plotH * (v.Value / (double)maxValue);
                    var ring = new Ellipse
                    {
                        Width = 9,
                        Height = 9,
                        Fill = new SolidColorBrush(series.Color),
                        Stroke = new SolidColorBrush(ThemeService.Surface),
                        StrokeThickness = 1.5,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(ring, hx - 4.5);
                    Canvas.SetTop(ring, y - 4.5);
                    Root.Children.Add(ring);
                }
            }

            var tip = new Border
            {
                Background = new SolidColorBrush(ThemeService.Surface),
                BorderBrush = new SolidColorBrush(
                    ThemeService.Blend(ThemeService.MutedInk, ThemeService.Surface, 0.6)
                ),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Child = rows,
                IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 8,
                    ShadowDepth = 2,
                    Opacity = 0.18,
                    Color = Colors.Black,
                },
            };
            tip.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double tipW = tip.DesiredSize.Width;
            double tipH = tip.DesiredSize.Height;
            double tx = hx + 14;
            if (tx + tipW > ActualWidth - 4)
                tx = hx - tipW - 14;
            tx = Math.Max(4, tx);
            double ty = PadTop + 6;
            Canvas.SetLeft(tip, tx);
            Canvas.SetTop(tip, ty);
            Root.Children.Add(tip);
        }
    }

    private void AddLine(
        double x1,
        double y1,
        double x2,
        double y2,
        Color color,
        double thickness,
        DoubleCollection? dash
    )
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            IsHitTestVisible = false,
        };
        if (dash is not null)
            line.StrokeDashArray = dash;
        Root.Children.Add(line);
    }

    /// <summary>按当前看法取一条线的数据：累计还是每格新增。</summary>
    private int?[] PickValues(TrendSeries series) =>
        IsCumulative ? series.Cumulative : series.Values;

    /// <summary>把「13」变成「13:00-14:00」，浮窗里读起来更清楚。</summary>
    private static string HourRange(string label)
    {
        // 跨天的小时档标签形如「11-30 13」，日期部分原样保留
        int space = label.IndexOf(' ');
        string day = space > 0 ? label[..(space + 1)] : string.Empty;
        string hourText = space > 0 ? label[(space + 1)..] : label;
        if (!int.TryParse(hourText, out int hour) || hour < 0 || hour > 23)
            return label;
        return $"{day}{hour:00}:00-{(hour + 1) % 24:00}:00";
    }

    /// <summary>
    /// 纵轴刻度：先留 5% 余量，再挑一个「看着舒服」的步长（1 / 2 / 5 / 25 / 50 / 75 / 150 …），
    /// 保证刻度落在 3~5 段之间，折线不会顶着天花板。
    /// </summary>
    private static (int Max, int Step) NiceAxis(int peak)
    {
        if (peak <= 0)
            return (4, 1);

        // 比例按「好看」程度排：1 / 2 / 5 最规整，其余是可用的补充
        double[] mantissas = { 1, 2, 5, 2.5, 1.5, 3, 4, 6, 7.5, 1.25, 8, 10 };
        double target = peak * 1.05;

        for (int exp = 0; exp <= 8; exp++)
        {
            double magnitude = Math.Pow(10, exp);
            foreach (double mantissa in mantissas)
            {
                double raw = mantissa * magnitude;
                // 次数只能是整数，1.25 / 12.5 这种落不到整数的比例直接跳过
                if (Math.Abs(raw - Math.Round(raw)) > 1e-9)
                    continue;

                int step = (int)Math.Round(raw);
                if (step < 1)
                    continue;

                int segments = (int)Math.Ceiling(target / step);
                if (segments < 3 || segments > 5)
                    continue;

                return (step * segments, step);
            }
        }

        // 兜底：万以上的极端值，直接按整百向上取
        int fallbackStep = (int)Math.Max(
            100,
            Math.Ceiling(target / 4 / 100.0) * 100
        );
        return (fallbackStep * 4, fallbackStep);
    }
}

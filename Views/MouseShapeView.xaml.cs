using Size = System.Windows.Size;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using PressViewer.Services;
using PressViewer.ViewModels;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using UserControl = System.Windows.Controls.UserControl;

namespace PressViewer.Views;

/// <summary>
/// 鼠标热力图：俯视的立体鼠标，左键 / 滚轮（中键）/ 右键各自着色。
/// 数字一律带千分位完整显示，左右键正面能装下 8 位数；滚轮较窄，位数多时折行（如「114,」/「514」）。
/// </summary>
public partial class MouseShapeView : UserControl
{
    // 画布 360×430，外面 Viewbox 等比缩放
    private const double MidX = 180;

    /// <summary>左右键的底边位置（下面就是机身）。</summary>
    private const double KeyBottom = 246;

    private const string BodyData =
        "M 180,8 C 252,8 310,54 316,132 C 321,198 318,302 296,358 "
        + "C 276,408 234,424 180,424 C 126,424 84,408 64,358 "
        + "C 42,302 39,198 44,132 C 50,54 108,8 180,8 Z";

    // 左右键贴着机身内沿（只留一条窄边），外缘顺着机身走，底边圆角收口
    private const string LeftKeyData =
        "M 178,12 C 114,12 60,52 53,130 C 47,176 47,212 56,230 "
        + "C 64,242 92,246 120,246 L 173,246 L 173,12 Z";

    private const string RightKeyData =
        "M 182,12 C 246,12 300,52 307,130 C 313,176 313,212 304,230 "
        + "C 296,242 268,246 240,246 L 187,246 L 187,12 Z";

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable<KeyCountItem>),
        typeof(MouseShapeView),
        new PropertyMetadata(null, (_, __) => { })
    );

    private readonly Canvas _root;
    private bool _subscribed;
    private System.Windows.Threading.DispatcherTimer? _timer;

    public IEnumerable<KeyCountItem>? ItemsSource
    {
        get => (IEnumerable<KeyCountItem>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>选择模式：左中右键可点，点一下抛出 KeyInvoked。</summary>
    public static readonly DependencyProperty PickerModeProperty = DependencyProperty.Register(
        nameof(PickerMode),
        typeof(bool),
        typeof(MouseShapeView),
        new PropertyMetadata(false, (d, _) => ((MouseShapeView)d).RedrawDeferred())
    );

    public bool PickerMode
    {
        get => (bool)GetValue(PickerModeProperty);
        set => SetValue(PickerModeProperty, value);
    }

    public static readonly DependencyProperty SelectedKeysProperty = DependencyProperty.Register(
        nameof(SelectedKeys),
        typeof(IEnumerable<string>),
        typeof(MouseShapeView),
        new PropertyMetadata(null, (d, _) => ((MouseShapeView)d).RedrawDeferred())
    );

    public IEnumerable<string>? SelectedKeys
    {
        get => (IEnumerable<string>?)GetValue(SelectedKeysProperty);
        set => SetValue(SelectedKeysProperty, value);
    }

    public event EventHandler<string>? KeyInvoked;

    /// <summary>
    /// 朴素模式（选择面板用）：不画热力色、不显示次数，只在键上写名字；
    /// 选中的那块刷成主题色。
    /// </summary>
    public static readonly DependencyProperty SimpleModeProperty = DependencyProperty.Register(
        nameof(SimpleMode),
        typeof(bool),
        typeof(MouseShapeView),
        new PropertyMetadata(false, (d, _) => ((MouseShapeView)d).RedrawDeferred())
    );

    public bool SimpleMode
    {
        get => (bool)GetValue(SimpleModeProperty);
        set => SetValue(SimpleModeProperty, value);
    }

    private bool IsPicked(string id) =>
        PickerMode
        && SelectedKeys is not null
        && SelectedKeys.Contains(
            string.IsNullOrEmpty(SelectionPrefix) ? id : $"{SelectionPrefix}:{id}"
        );

    /// <summary>
    /// 选中集合的 key 前缀。键盘和手柄都有 A / B 这些同名键，
    /// 用「来源:按键」拼出来的 token 比较，才不会串到一起。
    /// </summary>
    public static readonly DependencyProperty SelectionPrefixProperty = DependencyProperty.Register(
        nameof(SelectionPrefix),
        typeof(string),
        typeof(MouseShapeView),
        new PropertyMetadata(null, (d, _) => ((MouseShapeView)d).RedrawDeferred(force: true))
    );

    public string? SelectionPrefix
    {
        get => (string?)GetValue(SelectionPrefixProperty);
        set => SetValue(SelectionPrefixProperty, value);
    }

    /// <summary>把这块按键标记成可点的：点击落在它（或它的数字）上都会冒泡上来。</summary>
    private void WirePick(FrameworkElement element, string id)
    {
        element.Tag = id;
        element.Cursor = System.Windows.Input.Cursors.Hand;

        // 悬停：只记录状态并改描边，不重建画布，否则元素被换掉会立刻触发 MouseLeave
        element.MouseEnter += (_, _) =>
        {
            if (!PickerMode || _hoverId == id)
                return;
            _hoverId = id;
            ApplyHover(id);
        };
        element.MouseLeave += (_, _) =>
        {
            if (!PickerMode || _hoverId != id)
                return;
            _hoverId = null;
            RestorePlate(id);
        };
    }

    /// <summary>
    /// 把重绘挪到输入事件之后再走：点击时 SelectedKeys 一变就会重画，
    /// 如果直接在 MouseLeftButtonDown 的处理里清空画布，指针下那一块被换掉，下一次点击就落空了。
    /// </summary>
    private void RedrawDeferred(bool force = false)
    {
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => Redraw(force))
        );
    }

    /// <summary>悬停结束：按「是否已选」把描边改回去，不重建整张图。</summary>
    private void RestorePlate(string id)
    {
        Color outline = ThemeService.Blend(
            ThemeService.HeatIdle,
            ThemeService.MutedInk,
            ThemeService.IsDark ? 0.55 : 0.35
        );
        bool picked = IsPicked(id);
        var brush = new SolidColorBrush(picked ? ThemeService.Accent : outline);
        double thickness = picked ? 2.8 : 1.4;

        foreach (var child in _root.Children)
        {
            if (child is not FrameworkElement fe || fe.Tag as string != id)
                continue;
            switch (fe)
            {
                case System.Windows.Shapes.Path path:
                    path.Stroke = brush;
                    path.StrokeThickness = thickness;
                    if (SimpleMode)
                        path.Fill = picked
                            ? new SolidColorBrush(ThemeService.Accent)
                            : Grad3(ThemeService.HeatIdle, ThemeService.IsDark);
                    break;
                case Border border:
                    border.BorderBrush = brush;
                    border.BorderThickness = new Thickness(thickness);
                    if (SimpleMode)
                        border.Background = picked
                            ? new SolidColorBrush(ThemeService.Accent)
                            : Grad3(ThemeService.HeatIdle, ThemeService.IsDark);
                    break;
            }
        }
    }

    private string _signature = string.Empty;

    /// <summary>当前鼠标悬停的按键 id。存在字段里，重绘时再画，就能一直保持高亮。</summary>
    private string? _hoverId;

    /// <summary>悬停提示会临时改描边，用 force 跳过「内容没变就不重绘」的判定。</summary>

    /// <summary>从命中的元素往上找，看点到的是哪一块按键。</summary>
    private static string? HitId(object? source)
    {
        var node = source as DependencyObject;
        while (node is not null)
        {
            if (node is FrameworkElement fe && fe.Tag is string id)
                return id;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    public MouseShapeView()
    {
        InitializeComponent();
        _root = Root;

        // 点在按键或它的数字上都会冒泡到画布，这里统一判定落到哪一块
        _root.MouseLeftButtonDown += (_, e) =>
        {
            if (!PickerMode)
                return;
            if (HitId(e.OriginalSource) is string id)
            {
                KeyInvoked?.Invoke(this, id);
                e.Handled = true;
            }
        };

        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                ThemeService.Changed += OnThemeChanged;
                _subscribed = true;
            }
            Redraw();

            _timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(700),
            };
            _timer.Tick += (_, _) => Redraw();
            _timer.Start();
        };
        Unloaded += (_, _) =>
        {
            _timer?.Stop();
            _timer = null;
            if (_subscribed)
            {
                ThemeService.Changed -= OnThemeChanged;
                _subscribed = false;
            }
        };
    }

    private void OnThemeChanged() => Redraw(force: true);

    private int CountOf(string key) => ItemsSource?.FirstOrDefault(x => x.Key == key)?.Count ?? 0;

    private void Redraw(bool force = false)
    {
        if (!IsLoaded)
            return;

        bool dark = ThemeService.IsDark;

        int left = CountOf("Left");
        int middle = CountOf("Middle");
        int right = CountOf("Right");

        // 内容没变就别重建（700ms 的轮询会白白冲掉悬停效果）
        string signature =
            $"{left}|{middle}|{right}|{dark}|{PickerMode}|{SimpleMode}|"
            + string.Join(",", SelectedKeys ?? Array.Empty<string>());
        if (!force && signature == _signature)
            return;
        _signature = signature;

        _root.Children.Clear();

        int max = new[] { 1, left, middle, right }.Max();
        int min = new[] { left, middle, right }.Where(v => v > 0).DefaultIfEmpty(1).Min();

        Color outline = ThemeService.Blend(ThemeService.HeatIdle, ThemeService.MutedInk, dark ? 0.55 : 0.35);
        Color bodyTop = dark
            ? ThemeService.Blend(ThemeService.Surface, Colors.White, 0.10)
            : Colors.White;
        Color bodyBottom = dark
            ? ThemeService.Blend(ThemeService.Surface, Colors.Black, 0.42)
            : ThemeService.Blend(ThemeService.Surface, ThemeService.MutedInk, 0.18);

        // 落影：整只鼠标压在地面上
        var shadow = PathOf(BodyData, new SolidColorBrush(Alpha(Colors.Black, dark ? (byte)150 : (byte)46)), null, 0);
        shadow.RenderTransform = new TranslateTransform(0, 12);
        shadow.Effect = new BlurEffect { Radius = 18, RenderingBias = RenderingBias.Performance };
        _root.Children.Add(shadow);

        // 机身
        var body = PathOf(BodyData, new LinearGradientBrush(bodyTop, bodyBottom, new Point(0.5, 0), new Point(0.5, 1)), outline, 1.6);
        _root.Children.Add(body);

        // 左键 / 右键
        var (leftBg, leftFg) = ThemeService.Heat(left, max, min);
        var (rightBg, rightFg) = ThemeService.Heat(right, max, min);

        // 选择面板里不上热力色：三块都用同一个底，只靠名字辨认
        if (SimpleMode)
        {
            Color idle = ThemeService.HeatIdle;
            Color names = ThemeService.HeatText(idle);
            leftBg = rightBg = idle;
            leftFg = rightFg = names;
        }

        AddKey(LeftKeyData, leftBg, outline, dark, out var leftPlate);
        AddKey(RightKeyData, rightBg, outline, dark, out var rightPlate);

        // 滚轮（中键）：加宽的口袋，数字可折行
        DrawWheel(middle, max, min, dark, outline, out var wheelPlate);

        // 三块按键都可点：标记好 id，点击会冒泡到画布统一处理
        WirePick(leftPlate, "Left");
        WirePick(rightPlate, "Right");
        WirePick(wheelPlate, "Middle");

        var accentBrush = new SolidColorBrush(ThemeService.Accent);
        if (PickerMode)
        {
            if (IsPicked("Left"))
            {
                leftPlate.Fill = SimpleMode ? accentBrush : leftPlate.Fill;
                leftPlate.Stroke = accentBrush;
                leftPlate.StrokeThickness = 2.8;
            }
            if (IsPicked("Right"))
            {
                rightPlate.Fill = SimpleMode ? accentBrush : rightPlate.Fill;
                rightPlate.Stroke = accentBrush;
                rightPlate.StrokeThickness = 2.8;
            }
            if (IsPicked("Middle"))
            {
                if (SimpleMode)
                    wheelPlate.Background = accentBrush;
                wheelPlate.BorderBrush = accentBrush;
                wheelPlate.BorderThickness = new Thickness(2.8);
            }
            if (_hoverId is "Left" or "Right" or "Middle")
                ApplyHover(_hoverId!);
        }

        if (SimpleMode)
        {
            // 不写次数，只写名字；选中那块用反色字压主题色
            AddCaption("Left", 112, 156, leftFg, 22);
            AddCaption("Right", 248, 156, rightFg, 22);
            return;
        }

        // 左右键数字：贴着外侧居中，纵向略偏下，避开中间的滚轮
        AddNumber(NumberFormatService.Format(left), 112, 178, leftFg, leftBg, 84, 30);
        AddNumber(NumberFormatService.Format(right), 248, 178, rightFg, rightBg, 84, 30);
    }

    /// <summary>把悬停中的那块按键描边换成主题色（重绘后由 Redraw 调用，所以能一直亮着）。</summary>
    private void ApplyHover(string id)
    {
        var brush = new SolidColorBrush(ThemeService.Accent) { Opacity = 0.75 };
        foreach (var child in _root.Children)
        {
            if (child is not FrameworkElement fe || fe.Tag as string != id)
                continue;
            switch (fe)
            {
                case System.Windows.Shapes.Path path:
                    path.Stroke = brush;
                    path.StrokeThickness = 3.2;
                    break;
                case Border border:
                    border.BorderBrush = brush;
                    border.BorderThickness = new Thickness(3.2);
                    break;
            }
        }
    }

    /// <summary>朴素模式下的按键名，居中放在指定位置。</summary>
    private void AddCaption(string text, double cx, double cy, Color fg, double size)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(fg),
            IsHitTestVisible = false,
        };
        _root.Children.Add(block);
        var box = TextSize(block);
        Canvas.SetLeft(block, cx - box.Width / 2);
        Canvas.SetTop(block, cy - box.Height / 2);
    }

    private void AddKey(string data, Color bg, Color outline, bool dark, out Path plate)
    {
        var keyShadow = PathOf(data, new SolidColorBrush(Alpha(Colors.Black, dark ? (byte)150 : (byte)48)), null, 0);
        keyShadow.RenderTransform = new TranslateTransform(0, 5);
        keyShadow.Effect = new BlurEffect { Radius = 10, RenderingBias = RenderingBias.Performance };
        _root.Children.Add(keyShadow);

        plate = PathOf(data, Grad3(bg, dark), outline, 1.4);
        _root.Children.Add(plate);

        // 键面高光：左上到右下的柔光块（不参与命中测试，否则会挡住键面的点击）
        var gloss = PathOf(data, Grad3Gloss(dark), null, 0);
        gloss.IsHitTestVisible = false;
        _root.Children.Add(gloss);
    }

    /// <summary>滚轮：竖长的胶囊，中键次数写在里面，超过 4 个字符就折行。</summary>
    private void DrawWheel(int count, int max, int min, bool dark, Color outline, out Border wheel)
    {
        const double w = 58;
        const double h = 104;
        double x = MidX - w / 2;
        const double y = 32;

        var (heatBg, heatFg) = ThemeService.Heat(count, max, min);
        Color bg = SimpleMode ? ThemeService.HeatIdle : heatBg;
        Color fg = ThemeService.HeatText(bg);

        var shadow = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(w / 2),
            Background = new SolidColorBrush(Alpha(Colors.Black, dark ? (byte)150 : (byte)50)),
            Effect = new BlurEffect { Radius = 6, RenderingBias = RenderingBias.Performance },
            RenderTransform = new TranslateTransform(0, 3),
        };
        Canvas.SetLeft(shadow, x);
        Canvas.SetTop(shadow, y);
        _root.Children.Add(shadow);

        var plate = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(w / 2),
            Background = Grad3(bg, dark),
            BorderBrush = new SolidColorBrush(outline),
            BorderThickness = new Thickness(1.4),
        };
        Canvas.SetLeft(plate, x);
        Canvas.SetTop(plate, y);
        _root.Children.Add(plate);
        wheel = plate;

        // 轮面靠三段渐变本身出体积，不再叠竖向高光条（那条细线看着像多余的缝）

        if (SimpleMode)
        {
            // 朴素模式：滚轮太窄放不下单词，写成 MMB（Middle Mouse Button）的简写
            var caption = new TextBlock
            {
                Text = "MMB",
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                Foreground = new SolidColorBrush(fg),
                IsHitTestVisible = false,
            };
            _root.Children.Add(caption);
            var csize = TextSize(caption);
            Canvas.SetLeft(caption, x + w / 2 - csize.Width / 2);
            Canvas.SetTop(caption, y + h / 2 - csize.Height / 2);
            return;
        }

        var text = NumberFormatService.Format(count);
        var lines = WrapDigits(text, 4);
        var block = new TextBlock
        {
            Text = string.Join("\n", lines),
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(count > 0 ? fg : ThemeService.Blend(fg, bg, 0.45)),
            IsHitTestVisible = false,
        };

        double baseSize = lines.Count <= 1 ? 18 : lines.Count == 2 ? 16 : 14;
        Fit(block, w - 14, h - 16, baseSize);
        block.LineHeight = Math.Round(block.FontSize * 1.15, 1);

        _root.Children.Add(block);
        var bs = TextSize(block);
        Canvas.SetLeft(block, x + w / 2 - bs.Width / 2);
        Canvas.SetTop(block, y + h / 2 - bs.Height / 2);
    }

    /// <summary>按键上的完整数字；宽了就缩字号，下限 6.5。</summary>
    private void AddNumber(string text, double cx, double cy, Color fg, Color bg, double maxWidth, double baseSize)
    {
        var block = new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeService.Blend(fg, bg, 0.12)),
            IsHitTestVisible = false,
        };

        Fit(block, maxWidth, 120, baseSize);
        _root.Children.Add(block);
        var size = TextSize(block);
        Canvas.SetLeft(block, cx - size.Width / 2);
        Canvas.SetTop(block, cy - size.Height / 2);
    }

    /// <summary>文字实际尺寸：元素已在画布上时用 Measure 的真实结果，拿不到才退回估算
    /// （数字按 0.56em、非 ASCII 按 1em，多行按行数累加高度）。</summary>
    private static Size TextSize(TextBlock tb)
    {
        tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size measured = tb.DesiredSize;
        if (measured.Width > 0.5 && measured.Height > 0.5)
        {
            return measured;
        }

        string text = tb.Text ?? string.Empty;
        string[] parts = text.Split('\n');
        double widest = 0;
        foreach (string line in parts)
        {
            double w = 0;
            foreach (char c in line)
                w += (c > 127 ? 1.0 : 0.56) * tb.FontSize;
            widest = Math.Max(widest, w);
        }
        return new Size(widest, parts.Length * tb.FontSize * 1.22);
    }

    /// <summary>按估算宽度 / 高度把字号压到塞得下，下限 6.5。</summary>
    private static void Fit(TextBlock tb, double maxWidth, double maxHeight, double baseSize)
    {
        string text = tb.Text ?? string.Empty;
        string[] parts = text.Split('\n');
        double widestEm = 0;
        foreach (string line in parts)
        {
            double em = 0;
            foreach (char c in line)
                em += c > 127 ? 1.0 : 0.56;
            widestEm = Math.Max(widestEm, em);
        }
        widestEm = Math.Max(0.56, widestEm);

        double byWidth = maxWidth / widestEm;
        double byHeight = maxHeight / (parts.Length * 1.22);
        tb.FontSize = Math.Max(6.5, Math.Min(baseSize, Math.Min(byWidth, byHeight)));
    }

    /// <summary>
    /// 把带千分位的数字按逗号切成小段，每行最多 maxChars 个字符。
    /// 例：12,345,678 → ["12,", "345,", "678"]，114,514 → ["114,", "514"]。
    /// </summary>
    internal static List<string> WrapDigits(string text, int maxChars)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
            return lines;

        string buffer = string.Empty;
        foreach (char ch in text)
        {
            buffer += ch;
            bool atComma = ch == ',';
            if (atComma && buffer.Length >= maxChars - 1)
            {
                lines.Add(buffer);
                buffer = string.Empty;
            }
            else if (!atComma && buffer.Length >= maxChars)
            {
                lines.Add(buffer);
                buffer = string.Empty;
            }
        }
        if (buffer.Length > 0)
            lines.Add(buffer);

        // 最后一行只剩逗号之类的碎片时并回上一行
        if (lines.Count > 1 && lines[^1].Trim(',').Length == 0)
        {
            lines[^2] += lines[^1];
            lines.RemoveAt(lines.Count - 1);
        }
        return lines;
    }

    // ---------- 画图工具 ----------

    private static Path PathOf(string data, Brush? fill, Color? stroke, double thickness) =>
        new()
        {
            Data = Geometry.Parse(data),
            Fill = fill,
            Stroke = stroke is { } s ? new SolidColorBrush(s) : null,
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
        };

    /// <summary>三段渐变：顶部提亮、中段本色、底部压暗。</summary>
    private static LinearGradientBrush Grad3(Color bg, bool dark)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
        };
        brush.GradientStops.Add(new GradientStop(ThemeService.Blend(bg, Colors.White, dark ? 0.16 : 0.34), 0));
        brush.GradientStops.Add(new GradientStop(bg, 0.52));
        brush.GradientStops.Add(new GradientStop(ThemeService.Blend(bg, Colors.Black, dark ? 0.18 : 0.10), 1));
        return brush;
    }

    /// <summary>键面柔光：左上亮、右下消失。</summary>
    private static LinearGradientBrush Grad3Gloss(bool dark) =>
        new(
            Alpha(Colors.White, dark ? (byte)30 : (byte)110),
            Alpha(Colors.White, 0),
            new Point(0.2, 0),
            new Point(0.8, 0.7)
        );

    private static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
}

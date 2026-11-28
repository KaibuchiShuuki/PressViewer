using System;
using System.Windows.Media;
using PressViewer.Services;
using Color = System.Windows.Media.Color;

namespace PressViewer.Views;

/// <summary>
/// 折线配色：第一条用主题色，其余用手挑的一组色相，彼此拉得开。
/// 不用「主题色 + 小幅偏移」——薄荷汽水那种青色偏 +30° 还是青，两条线看着一样。
/// </summary>
public static class TrendPalette
{
    /// <summary>除第一条外的固定色相（橙、紫、蓝、玫红、黄绿、红、青）。</summary>
    private static readonly double[] Hues = { 28, 276, 205, 330, 92, 0, 188 };

    public static Color For(int index, bool dark)
    {
        var accent = ThemeService.Accent;
        if (index == 0)
            return accent;

        int step = (index - 1) % Hues.Length;
        int cycle = (index - 1) / Hues.Length;
        // 同一色相重复使用时，靠饱和度和明度再拉开一点
        double saturation = (dark ? 0.68 : 0.76) - cycle * 0.12;
        double value = (dark ? 0.96 : 0.76) - cycle * 0.1;
        return FromHsv((Hues[step] + cycle * 9) % 360, saturation, value);
    }

    /// <summary>悬浮提示里的文字色：亮底用深字。</summary>
    public static Color TextOn(Color background) => ThemeService.HeatText(background);

    private static Color FromHsv(double h, double s, double v)
    {
        h = (h + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255)
        );
    }
}

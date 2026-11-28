using System;
using System.Windows.Media;
using PressViewer.Services;
using Color = System.Windows.Media.Color;

namespace PressViewer.Views;

/// <summary>
/// 折线配色：第一条用主题色，其余围绕主题色旋转色相，保证同一套主题下互相能区分。
/// </summary>
public static class TrendPalette
{
    private static readonly double[] HueOffsets = { 0, 32, -34, 66, -68, 100, -102, 140 };

    public static Color For(int index, bool dark)
    {
        var accent = ThemeService.Accent;
        if (index == 0)
            return accent;

        int step = (index - 1) % HueOffsets.Length;
        int cycle = (index - 1) / HueOffsets.Length;
        double offset = HueOffsets[step] + cycle * 18;
        double saturation = dark ? 0.62 : 0.72;
        double value = dark ? 0.96 : 0.78;
        return FromHsv((Hue(accent) + offset + 360) % 360, saturation, value);
    }

    /// <summary>悬浮提示里的文字色：亮底用深字。</summary>
    public static Color TextOn(Color background) => ThemeService.HeatText(background);

    private static double Hue(Color c)
    {
        double r = c.R / 255.0,
            g = c.G / 255.0,
            b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta <= 0.0001)
            return 0;

        double h;
        if (Math.Abs(max - r) < 0.0001)
            h = 60 * (((g - b) / delta) % 6);
        else if (Math.Abs(max - g) < 0.0001)
            h = 60 * ((b - r) / delta + 2);
        else
            h = 60 * ((r - g) / delta + 4);
        return (h + 360) % 360;
    }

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

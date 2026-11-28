using System;

namespace PressViewer.Services;

/// <summary>
/// 按小时分桶的公共规则。
/// 1.1.3 起压缩改为「每个键每小时一行」，比按天汇总保留更多信息。
/// 早期按天汇总的数据没有小时信息，迁移时按工作时段平均摊开。
/// </summary>
public static class HourlyBucket
{
    /// <summary>摊平旧数据时使用的工作时段：08:00–23:59，共 16 小时。</summary>
    public const int FirstWorkHour = 8;

    public const int LastWorkHour = 23;

    public const int WorkHourCount = LastWorkHour - FirstWorkHour + 1;

    /// <summary>把某天某个键的总次数摊到 24 个小时上，总和保持不变。</summary>
    public static int[] Spread(int total)
    {
        var hours = new int[24];
        if (total <= 0)
            return hours;

        // 次数比工作时段还少，全放到上班那一小时，免得每个小时都是 0.5 次
        if (total < WorkHourCount)
        {
            hours[FirstWorkHour] = total;
            return hours;
        }

        int each = total / WorkHourCount;
        int extra = total % WorkHourCount;
        for (int i = 0; i < WorkHourCount; i++)
            hours[FirstWorkHour + i] = each + (i < extra ? 1 : 0);
        return hours;
    }

    /// <summary>把 yyyy-MM-dd 与小时拼成桶起点。</summary>
    public static DateTime ToBucket(string day, int hour)
    {
        if (
            DateTime.TryParseExact(
                day,
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var date
            )
        )
        {
            return date.AddHours(Math.Clamp(hour, 0, 23));
        }

        return DateTime.Today;
    }
}

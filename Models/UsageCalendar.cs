using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace PressViewer.Models;

/// <summary>日历里的一格：有记录的日期，或月初月末补位的空格。</summary>
public sealed class UsageDayCell
{
    public DateTime? Date { get; init; }

    /// <summary>格子里显示的日号；补位格为空。</summary>
    public string DayText { get; init; } = string.Empty;

    /// <summary>当天有使用记录（决定是否显示悬停提示）。</summary>
    public bool HasUsage { get; init; }

    public Brush Background { get; init; } = Brushes.Transparent;

    public Brush Foreground { get; init; } = Brushes.Transparent;

    public string ToolTipDate { get; init; } = string.Empty;

    public string ToolTipDuration { get; init; } = string.Empty;

    /// <summary>修正时长（次要信息）；没有事件数据时为空。</summary>
    public string ToolTipCorrected { get; init; } = string.Empty;

    public Visibility ToolTipVisibility => HasUsage ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class UsageWeekRow
{
    public ObservableCollection<UsageDayCell> Days { get; } = new();
}

public sealed class UsageMonthCalendar
{
    public string Title { get; init; } = string.Empty;

    public ObservableCollection<UsageWeekRow> Weeks { get; } = new();
}

/// <summary>月内某一天的柱状图数据。</summary>
public sealed class UsageBarItem
{
    public int Day { get; init; }

    public long Seconds { get; init; }

    public string ToolTip { get; init; } = string.Empty;
}

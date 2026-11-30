using System;
using System.Windows.Threading;

namespace PressViewer.Services;

/// <summary>
/// 统一的跨日检测：一个定时器盯住系统日期，跨过午夜时通知所有依赖「今天」的视图模型。
/// 键盘、鼠标、手柄都订阅同一个事件，避免各自靠「下一次输入」才发现换天。
/// </summary>
public static class DayRollover
{
    private static readonly DispatcherTimer Timer;
    private static DateTime _currentDay = DateTime.Today;

    /// <summary>跨过午夜时触发（UI 线程）。</summary>
    public static event EventHandler? Rolled;

    public static DateTime CurrentDay => _currentDay;

    static DayRollover()
    {
        Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        Timer.Tick += (_, _) => Check();
        Timer.Start();
    }

    /// <summary>立即检查一次；跨天则触发 Rolled，否则什么都不做。</summary>
    public static void Check()
    {
        var today = DateTime.Today;
        if (today == _currentDay)
            return;

        _currentDay = today;
        Rolled?.Invoke(null, EventArgs.Empty);
    }
}

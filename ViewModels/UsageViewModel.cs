using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PressViewer.Models;
using PressViewer.Services;
using PressViewer.Services.Interfaces;

namespace PressViewer.ViewModels;

public partial class UsageViewModel : ViewModelBase
{
    // 服务数据跟服务目录走（app 的同级 service\data）；找不到时回退旧位置。
    private static readonly string DbPath = ResolveDbPath();
    private const string LegacyDbPath = @"C:\ProgramData\XAssistant\UsageTracker\pc_usage.db";

    private static string ResolveDbPath()
    {
        try
        {
            string sibling = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "service", "data", "pc_usage.db")
            );
            if (File.Exists(sibling))
                return sibling;
        }
        catch
        {
            // 忽略路径异常，走旧位置
        }
        return LegacyDbPath;
    }
    private const string PipeName = "UsageTrackerPipe";
    private readonly DispatcherTimer _refreshTimer;
    private readonly ILogger<UsageViewModel> _logger;
    private readonly IConfigurationService _config;

    /// <summary>按自然日缓存的使用秒数，用来在主题切换时重算日历颜色，不必重读数据库。</summary>
    private readonly Dictionary<DateTime, (long Seconds, long? Corrected)> _usageByDay = new();

    private string? _lastCleanupCutoff;

    [ObservableProperty]
    private string _todayUsageText = "00:00:00";

    [ObservableProperty]
    private ObservableCollection<DailyUsage> _history = new();

    [ObservableProperty]
    private UsageMonthCalendar? _calendarMonth;

    [ObservableProperty]
    private ObservableCollection<UsageBarItem> _monthlyBars = new();

    [ObservableProperty]
    private string _monthTitle = string.Empty;

    [ObservableProperty]
    private int _selectedYear;

    [ObservableProperty]
    private int _selectedMonth;

    [ObservableProperty]
    private bool _canGoNextMonth;

    /// <summary>日历可选的年份（有记录的年份到今年）。</summary>
    public ObservableCollection<int> Years { get; } = new();

    public IReadOnlyList<int> Months { get; } = Enumerable.Range(1, 12).ToArray();

    private bool _syncingCalendar;
    private static DateTime ThisMonthStart => new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private long _todayCorrectedSeconds; // 根据事件时间戳计算的今日总秒数（仅作兜底）

    private volatile bool _isRefreshing;

    [ObservableProperty]
    private ObservableCollection<SessionEvent> _sessionEvents = new();

    public UsageViewModel(ILogger<UsageViewModel> logger, IConfigurationService config)
    {
        _logger = logger;
        _config = config;
        ThemeService.Changed += OnThemeChanged;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (_isRefreshing)
                return;
            _isRefreshing = true;
            try
            {
                // 今日时长首页也要用，任何页面都刷新；历史与日历只在统计页可见时才重建
                await RefreshTodayAsync();
                if (!_isActive)
                    return;
                await LoadHistoryAsync();
                await LoadSessionEventsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "定时刷新数据失败");
            }
            finally
            {
                _isRefreshing = false;
            }
        };
        var today = DateTime.Today;
        _selectedYear = today.Year;
        _selectedMonth = today.Month;
        _refreshTimer.Start();
        _ = RefreshAllAsync();
    }

    /// <summary>统计页是否可见；不可见时只刷新今日时长，跳过历史与日历重建。</summary>
    private bool _isActive;

    /// <summary>统计页可见性变化；首次进入时补一次全量加载。</summary>
    public void SetActive(bool active)
    {
        if (_isActive == active)
        {
            return;
        }

        _isActive = active;
        if (active)
        {
            _ = RefreshAllAsync();
        }
    }

    private async Task RefreshAllAsync()
    {
        _logger.LogInformation("开始刷新全部数据");
        await RefreshTodayAsync();
        await LoadHistoryAsync();
        await LoadSessionEventsAsync();
    }

    private async Task<long> RefreshTodayAsync()
    {
        try
        {
            // 今日时长以服务写入 DailyUsage 的屏幕活动秒数为准：
            // 服务端按自然日累计、跨午夜已拆分，而事件时间戳只是「服务在跑」，会把挂机算进去。
            var seconds = LoadTodaySecondsFromDb();
            if (seconds <= 0)
                seconds = await GetTodaySecondsFromPipeAsync();
            if (seconds <= 0)
                seconds = _todayCorrectedSeconds;

            var ts = TimeSpan.FromSeconds(seconds);
            TodayUsageText =
                ts.TotalDays >= 1
                    ? $"{(int)ts.TotalDays} 天 {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";

            return seconds;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取今日使用时长失败，回退到数据库");
            try
            {
                var dbSeconds = LoadTodaySecondsFromDb();
                var ts = TimeSpan.FromSeconds(dbSeconds);
                TodayUsageText =
                    $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2} (数据库)";
                return dbSeconds;
            }
            catch (Exception dbEx)
            {
                _logger.LogError(dbEx, "数据库读取今日秒数也失败");
                TodayUsageText = "无法获取";
                return 0;
            }
        }
    }

    private async Task LoadHistoryAsync()
    {
        var list = new ObservableCollection<DailyUsage>();
        await Task.Run(() =>
        {
            try
            {
                // 1. 读取数据库原始记录
                using var conn = new SqliteConnection($"Data Source={DbPath}");
                conn.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT Date, Seconds FROM DailyUsage ORDER BY Date DESC LIMIT 2000";
                var dbRecords = new List<DailyUsage>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        dbRecords.Add(
                            new DailyUsage
                            {
                                Date = reader.GetString(0),
                                Seconds = reader.GetInt64(1),
                            }
                        );
                    }
                }

                // 2. 从事件时间戳计算每一天的实际总秒数（已完成段），并收集修正原因
                var eventDailySeconds = new Dictionary<string, long>();
                // 跨午夜会话造成的归属差异：键为日期，值为「修正值相对数据库记录的增减秒数」
                var straddleDeltas = new Dictionary<string, long>();
                // 跨午夜会话的原因文本，按日期收集
                var straddleNotes = new Dictionary<string, List<string>>();
                // 存在未配对结束事件（缺少开始事件）的日期
                var unmatchedDates = new List<string>();
                cmd.CommandText =
                    @"
                    SELECT Id, EventType, Timestamp, Date
                    FROM SessionEvents
                    ORDER BY Id ASC";
                using (var reader = cmd.ExecuteReader())
                {
                    DateTime? segmentStart = null;
                    foreach (var row in reader.Cast<System.Data.Common.DbDataRecord>())
                    {
                        var eventType = reader.GetString(1);
                        var timestampStr = reader.GetString(2);
                        if (!DateTime.TryParse(timestampStr, out var currTime))
                            continue;

                        if (eventType == "ServiceStarted" || eventType == "Resume")
                        {
                            segmentStart = currTime;
                        }
                        else if (
                            (eventType == "Suspend" || eventType == "ServiceStopped")
                            && segmentStart.HasValue
                        )
                        {
                            var start = segmentStart.Value;
                            // 跨午夜的会话段按自然日拆分，避免整段被记到结束当天
                            var byDay = SplitSegmentByDay(start, currTime);
                            foreach (var (dayKey, seconds) in byDay)
                            {
                                eventDailySeconds[dayKey] =
                                    eventDailySeconds.GetValueOrDefault(dayKey) + seconds;
                            }

                            // 服务按「会话整段记在开始日」记账；跨午夜时记录归属差异供原因展示
                            if (start.Date != currTime.Date)
                            {
                                var startKey = start.ToString("yyyy-MM-dd");
                                var startDaySec = byDay[startKey];
                                var crossOut = byDay.Values.Sum() - startDaySec;
                                if (crossOut > 0)
                                {
                                    straddleDeltas[startKey] =
                                        straddleDeltas.GetValueOrDefault(startKey) - crossOut;
                                    if (!straddleNotes.ContainsKey(startKey))
                                        straddleNotes[startKey] = new List<string>();
                                    straddleNotes[startKey]
                                        .Add(
                                            $"会话 {start:MM-dd HH:mm}→{currTime:HH:mm} 跨午夜，其中 {FormatSecondsShort(crossOut)} 实属次日"
                                        );
                                }
                                foreach (var (dayKey, seconds) in byDay)
                                {
                                    if (dayKey == startKey)
                                        continue;
                                    straddleDeltas[dayKey] =
                                        straddleDeltas.GetValueOrDefault(dayKey) + seconds;
                                    if (!straddleNotes.ContainsKey(dayKey))
                                        straddleNotes[dayKey] = new List<string>();
                                    straddleNotes[dayKey]
                                        .Add(
                                            $"会话 {start:MM-dd HH:mm}→{currTime:HH:mm} 跨午夜，{FormatSecondsShort(seconds)} 实属本日"
                                        );
                                }
                            }
                            segmentStart = null;
                        }
                        else if (eventType == "Suspend" || eventType == "ServiceStopped")
                        {
                            // 结束事件没有匹配的开始事件（服务记录缺失）
                            var dayKey = currTime.ToString("yyyy-MM-dd");
                            if (!unmatchedDates.Contains(dayKey))
                                unmatchedDates.Add(dayKey);
                        }
                    }

                    // 仍有未关闭的开始事件且不在今日，说明缺少结束事件
                    if (
                        segmentStart.HasValue
                        && segmentStart.Value.Date != DateTime.Today
                        && !unmatchedDates.Contains(segmentStart.Value.ToString("yyyy-MM-dd"))
                    )
                    {
                        unmatchedDates.Add(segmentStart.Value.ToString("yyyy-MM-dd"));
                    }
                }

                // 3. 对比并填充修正值与原因
                _usageByDay.Clear();
                foreach (var record in dbRecords)
                {
                    if (eventDailySeconds.TryGetValue(record.Date, out var corrected))
                    {
                        record.CorrectedSeconds = corrected;

                        var notes = straddleNotes.GetValueOrDefault(
                            record.Date,
                            new List<string>()
                        );
                        // 未被跨午夜拆分解释的差值：秒级计时误差或事件缺失
                        var explainedDelta = straddleDeltas.GetValueOrDefault(record.Date);
                        var residual = (corrected - record.Seconds) - explainedDelta;
                        if (Math.Abs(residual) > 5)
                        {
                            if (unmatchedDates.Contains(record.Date))
                                notes.Add("存在未配对的会话事件（开始/结束事件缺失）");
                            else
                                notes.Add(
                                    $"另有 {FormatSecondsShort(Math.Abs(residual))} 的计时差异"
                                );
                        }
                        if (notes.Count > 0)
                            record.CorrectionReason = string.Join("；", notes);
                    }
                    if (DateTime.TryParse(record.Date, out var day))
                        _usageByDay[day.Date] = (record.Seconds, record.CorrectedSeconds);
                    list.Add(record);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "后台加载历史记录失败");
            }
        });
        History = list;
        RefreshYearOptions();
        RebuildCalendar();
    }

    private void OnThemeChanged() => RebuildCalendar();

    partial void OnSelectedYearChanged(int value) => RebuildCalendar();

    partial void OnSelectedMonthChanged(int value) => RebuildCalendar();

    private DateTime SelectedMonthStart =>
        new(
            SelectedYear == 0 ? DateTime.Today.Year : SelectedYear,
            SelectedMonth == 0 ? DateTime.Today.Month : SelectedMonth,
            1
        );

    [RelayCommand]
    private void PreviousMonth() => GoToMonth(SelectedMonthStart.AddMonths(-1));

    [RelayCommand]
    private void NextMonth() => GoToMonth(SelectedMonthStart.AddMonths(1));

    private void GoToMonth(DateTime monthStart)
    {
        if (monthStart > ThisMonthStart)
            return;
        _syncingCalendar = true;
        SelectedYear = monthStart.Year;
        SelectedMonth = monthStart.Month;
        _syncingCalendar = false;
        RebuildCalendar();
    }

    /// <summary>按主题当前的深浅与色标，重画当前选中月份的日历。</summary>
    private void RebuildCalendar()
    {
        if (_syncingCalendar)
            return;

        var monthStart = SelectedMonthStart;
        if (monthStart > ThisMonthStart)
        {
            _syncingCalendar = true;
            SelectedYear = ThisMonthStart.Year;
            SelectedMonth = ThisMonthStart.Month;
            _syncingCalendar = false;
            monthStart = ThisMonthStart;
        }

        CalendarMonth = BuildMonth(monthStart);
        MonthlyBars = BuildBars(monthStart);
        MonthTitle = $"{monthStart.Year} 年 {monthStart.Month} 月";
        CanGoNextMonth = monthStart < ThisMonthStart;
    }

    /// <summary>当前月份的每日时长，供右侧柱状图使用。</summary>
    private ObservableCollection<UsageBarItem> BuildBars(DateTime monthStart)
    {
        var bars = new ObservableCollection<UsageBarItem>();
        int days = DateTime.DaysInMonth(monthStart.Year, monthStart.Month);
        for (int d = 1; d <= days; d++)
        {
            var date = new DateTime(monthStart.Year, monthStart.Month, d);
            _usageByDay.TryGetValue(date, out var usage);
            long seconds = usage.Seconds;
            bars.Add(
                new UsageBarItem
                {
                    Day = d,
                    Seconds = seconds,
                    ToolTip = seconds > 0
                        ? $"{date.Month} 月 {d} 日  {FormatSeconds(seconds)}"
                        : $"{date.Month} 月 {d} 日  无记录",
                }
            );
        }

        return bars;
    }

    /// <summary>按已加载的记录刷新年份下拉，最早记录年到今年。</summary>
    private void RefreshYearOptions()
    {
        int earliest = DateTime.Today.Year;
        if (_usageByDay.Count > 0)
            earliest = Math.Min(earliest, _usageByDay.Keys.Min(d => d.Year));

        var years = Enumerable.Range(earliest, DateTime.Today.Year - earliest + 1).ToList();
        if (!Years.SequenceEqual(years))
        {
            Years.Clear();
            foreach (var year in years)
                Years.Add(year);
        }
    }

    private UsageMonthCalendar BuildMonth(DateTime monthStart)
    {
        var month = new UsageMonthCalendar { Title = $"{monthStart.Year} 年 {monthStart.Month} 月" };
        var monthEnd = monthStart.AddMonths(1);
        // 周一排在每行第一格
        int offset = ((int)monthStart.DayOfWeek + 6) % 7;
        var cursor = monthStart.AddDays(-offset);
        while (cursor < monthEnd)
        {
            var week = new UsageWeekRow();
            for (int d = 0; d < 7; d++)
            {
                var date = cursor.AddDays(d);
                week.Days.Add(
                    date < monthStart || date >= monthEnd ? new UsageDayCell() : BuildCell(date)
                );
            }
            month.Weeks.Add(week);
            cursor = cursor.AddDays(7);
        }
        return month;
    }

    private UsageDayCell BuildCell(DateTime date)
    {
        bool has = _usageByDay.TryGetValue(date, out var usage);
        bool showTip = has && usage.Seconds > 0;

        Brush background;
        Brush foreground;
        if (!showTip)
        {
            // 没用过的日子不参与渐变，只留一个空格子
            background = Frozen(ThemeService.HeatIdle);
            foreground = Frozen(ThemeService.MutedInk);
        }
        else
        {
            // 实际使用大多落在 7~16 小时：按 18 小时封顶再做 gamma 拉伸，
            // 让日常区间的深浅拉开，同时保留「用得越久越深」。
            const double fullDayHours = 18.0;
            double ratio = Math.Clamp(usage.Seconds / (fullDayHours * 3600.0), 0.0, 1.0);
            double t = Math.Pow(ratio, 0.65);
            if (usage.Seconds > 0)
                t = Math.Max(t, 0.06);
            var (bg, _) = ThemeService.HeatFromT(t);
            if (ThemeService.IsDark)
            {
                // 浅色系色标（起点接近白）在暗底上直接铺会糊成白块：向卡片底色靠，越低热越淡。
                // 饱和色标（七彩虹光的红/蓝等）不能这样混，混进灰底会变成发脏的暗红，
                // 改用按热度缩放亮度，保住色相。
                if (Luminance(bg) > 0.66)
                    bg = ThemeService.Blend(ThemeService.HeatIdle, bg, 0.30 + 0.70 * t);
                else
                    bg = Scale(bg, 0.78 + 0.22 * t);
            }
            background = Frozen(bg);
            foreground = Frozen(ThemeService.HeatText(bg));
        }

        return new UsageDayCell
        {
            Date = date,
            DayText = date.Day.ToString(CultureInfo.InvariantCulture),
            HasUsage = showTip,
            Background = background,
            Foreground = foreground,
            ToolTipDate = date.ToString("M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN")),
            ToolTipDuration = showTip ? $"使用时长  {FormatSeconds(usage.Seconds)}" : string.Empty,
            ToolTipCorrected =
                showTip && usage.Corrected is long corrected
                    ? $"修正时长  {FormatSeconds(corrected)}"
                    : string.Empty,
        };
    }

    private static SolidColorBrush Frozen(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static double Luminance(System.Windows.Media.Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;

    private static System.Windows.Media.Color Scale(System.Windows.Media.Color c, double factor) =>
        System.Windows.Media.Color.FromRgb(
            (byte)Math.Clamp(c.R * factor, 0, 255),
            (byte)Math.Clamp(c.G * factor, 0, 255),
            (byte)Math.Clamp(c.B * factor, 0, 255));

    private async Task LoadSessionEventsAsync()
    {
        var events = new ObservableCollection<SessionEvent>();
        var dailyCorrectedSeconds = new Dictionary<string, long>();

        await Task.Run(() =>
        {
            var rawList = new List<SessionEvent>();
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath}");
                conn.Open();
                CleanupOldEvents(conn);
                var cmd = conn.CreateCommand();
                cmd.CommandText =
                    @"
                SELECT Id, EventType, Timestamp, Date, TotalSeconds
                FROM SessionEvents
                ORDER BY Id ASC";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    rawList.Add(
                        new SessionEvent
                        {
                            Id = reader.GetInt32(0),
                            EventType = reader.GetString(1),
                            Timestamp = reader.GetString(2),
                            Date = reader.GetString(3),
                            TotalSeconds = reader.GetInt64(4),
                        }
                    );
                }

                // _logger.LogInformation("从数据库读取到 {Count} 条事件记录", rawList.Count);

                // 遍历事件，用时间戳计算每个段的时长，并累加每日总秒数
                SessionEvent? segmentStartEvent = null;
                DateTime? segmentStartTime = null;

                for (int i = 0; i < rawList.Count; i++)
                {
                    var evt = rawList[i];
                    if (!DateTime.TryParse(evt.Timestamp, out DateTime currTime))
                    {
                        // _logger.LogWarning(
                        //     "事件 {Id} 的时间戳无法解析: {Timestamp}",
                        //     evt.Id,
                        //     evt.Timestamp
                        // );
                        continue;
                    }

                    if (evt.EventType == "ServiceStarted" || evt.EventType == "Resume")
                    {
                        segmentStartEvent = evt;
                        segmentStartTime = currTime;
                        evt.FormattedCumulativeUsage = evt.EventType == "Resume" ? "…" : "";
                        // _logger.LogDebug(
                        //     "会话段开始: 类型={Type}, 时间={Time}, ID={Id}",
                        //     evt.EventType,
                        //     evt.Timestamp,
                        //     evt.Id
                        // );
                    }
                    else if (evt.EventType == "Suspend" || evt.EventType == "ServiceStopped")
                    {
                        if (segmentStartEvent != null && segmentStartTime.HasValue)
                        {
                            long segmentSeconds = (long)
                                (currTime - segmentStartTime.Value).TotalSeconds;

                            // _logger.LogInformation(
                            //     "会话段结束: 开始={StartTime}, 结束={EndTime}, 日期={Date}, 段秒数={SegmentSeconds}s",
                            //     segmentStartTime.Value.ToString("yyyy-MM-dd HH:mm:ss"),
                            //     currTime.ToString("yyyy-MM-dd HH:mm:ss"),
                            //     evt.Date,
                            //     segmentSeconds
                            // );

                            // 跨午夜的会话段按自然日拆分，避免整段被记到结束当天
                            foreach (
                                var (dayKey, seconds) in SplitSegmentByDay(
                                    segmentStartTime.Value,
                                    currTime
                                )
                            )
                            {
                                if (!dailyCorrectedSeconds.ContainsKey(dayKey))
                                    dailyCorrectedSeconds[dayKey] = 0;
                                dailyCorrectedSeconds[dayKey] += seconds;
                            }

                            evt.FormattedCumulativeUsage = FormatSeconds(segmentSeconds);
                            if (segmentStartEvent.EventType == "Resume")
                                segmentStartEvent.FormattedCumulativeUsage = FormatSeconds(
                                    segmentSeconds
                                );

                            segmentStartEvent = null;
                            segmentStartTime = null;
                        }
                        else
                        {
                            // _logger.LogWarning(
                            //     "结束事件 {Id}（类型={Type}）没有匹配的开始事件",
                            //     evt.Id,
                            //     evt.EventType
                            // );
                            evt.FormattedCumulativeUsage = FormatSeconds(0);
                        }
                    }
                }

                // 处理末尾未结束的活跃段
                if (segmentStartEvent != null && segmentStartTime.HasValue)
                {
                    long activeSeconds = (long)(DateTime.Now - segmentStartTime.Value).TotalSeconds;

                    // _logger.LogInformation(
                    //     "存在未结束的活跃段: 开始时间={StartTime}, 当前实时秒数={ActiveSeconds}s",
                    //     segmentStartTime.Value.ToString("yyyy-MM-dd HH:mm:ss"),
                    //     activeSeconds
                    // );

                    // 注意：不再累加到 dailyCorrectedSeconds，活跃部分在 RefreshTodayAsync 中实时计算
                    segmentStartEvent.FormattedCumulativeUsage = FormatSeconds(activeSeconds);
                }
                else
                {
                    // _logger.LogInformation("没有未结束的活跃段");
                }

                // 计算相邻事件间隔
                for (int i = 0; i < rawList.Count; i++)
                {
                    if (i == 0)
                        rawList[i].TimeSincePrevious = "-";
                    else
                    {
                        if (
                            DateTime.TryParse(rawList[i - 1].Timestamp, out var prevTime)
                            && DateTime.TryParse(rawList[i].Timestamp, out var currTime)
                        )
                        {
                            rawList[i].TimeSincePrevious = FormatTimeSpan(currTime - prevTime);
                        }
                        else
                        {
                            rawList[i].TimeSincePrevious = "?";
                        }
                    }
                }

                // 倒序加入集合
                for (int i = rawList.Count - 1; i >= 0; i--)
                    events.Add(rawList[i]);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "后台加载会话事件失败");
            }
        });

        SessionEvents = events;
        _todayCorrectedSeconds = dailyCorrectedSeconds.TryGetValue(
            DateTime.Now.ToString("yyyy-MM-dd"),
            out var todaySec
        )
            ? todaySec
            : 0;

        // _logger.LogInformation(
        //     "加载会话事件完成：今日已完成会话秒数={CompletedSeconds}s, 活跃会话开始时间={ActiveStart}, 活跃实时秒数={ActiveSeconds}s",
        //     _todayCorrectedSeconds,
        //     activeStartTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "无",
        //     activeStartTime.HasValue ? (long)(DateTime.Now - activeStartTime.Value).TotalSeconds : 0
        // );
    }

    /// <summary>
    /// 按设置清掉过期的会话事件。同一天同一阈值只清一次；改了保留天数会立刻再清一次。
    /// </summary>
    private void CleanupOldEvents(SqliteConnection conn)
    {
        int days;
        try
        {
            days = _config.GetSessionEventRetentionDays();
        }
        catch
        {
            return;
        }
        if (days <= 0)
            return;

        var cutoff = DateTime.Today.AddDays(-days).ToString("yyyy-MM-dd");
        if (string.Equals(cutoff, _lastCleanupCutoff, StringComparison.Ordinal))
            return;

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM SessionEvents WHERE Date < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.ExecuteNonQuery();
            _lastCleanupCutoff = cutoff;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理过期会话事件失败");
        }
    }

    private static string FormatSeconds(long sec)
    {
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalDays >= 1
            ? $"{(int)ts.TotalDays}d {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    /// <summary>
    /// 中文短格式时长，如「48分22秒」「15分钟14秒」「5秒」。
    /// </summary>
    private static string FormatSecondsShort(long sec)
    {
        var ts = TimeSpan.FromSeconds(sec);
        if (ts.TotalDays >= 1)
            return $"{(int)ts.TotalDays}天 {ts.Hours}小时 {ts.Minutes}分";
        if (ts.TotalHours >= 1)
            return $"{ts.Hours}小时 {ts.Minutes}分";
        if (ts.Minutes > 0)
            return $"{ts.Minutes}分{ts.Seconds:D2}秒";
        return $"{ts.Seconds}秒";
    }

    /// <summary>
    /// 将会话段按自然日拆分，返回每天各自占用的秒数。
    /// 跨午夜的段（如 23:00 → 次日 01:00）会被拆到两天，避免整段记在开始或结束当天。
    /// </summary>
    private static Dictionary<string, long> SplitSegmentByDay(DateTime start, DateTime end)
    {
        var byDay = new Dictionary<string, long>();
        var cursor = start;
        while (cursor < end)
        {
            var nextMidnight = cursor.Date.AddDays(1);
            var segmentEnd = end < nextMidnight ? end : nextMidnight;
            var seconds = (long)(segmentEnd - cursor).TotalSeconds;
            if (seconds > 0)
            {
                var dayKey = cursor.ToString("yyyy-MM-dd");
                byDay[dayKey] = byDay.GetValueOrDefault(dayKey) + seconds;
            }
            cursor = segmentEnd;
        }
        return byDay;
    }

    private static string FormatTimeSpan(TimeSpan ts)
    {
        if (ts.TotalSeconds < 60)
            return $"{(int)ts.TotalSeconds}s";
        if (ts.TotalMinutes < 60)
            return $"{(int)ts.TotalMinutes}m {ts.Seconds}s";
        if (ts.TotalHours < 24)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
        return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
    }

    private static async Task<long> GetTodaySecondsFromPipeAsync()
    {
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.In);
        await client.ConnectAsync(2000);
        var buffer = new byte[256];
        var bytesRead = await client.ReadAsync(buffer, 0, buffer.Length);
        var data = Encoding.UTF8.GetString(buffer, 0, bytesRead);
        return long.Parse(data);
    }

    private static long LoadTodaySecondsFromDb()
    {
        if (!System.IO.File.Exists(DbPath))
            return 0;

        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Seconds FROM DailyUsage WHERE Date = $date";
        cmd.Parameters.AddWithValue("$date", DateTime.Today.ToString("yyyy-MM-dd"));
        var result = cmd.ExecuteScalar();
        return result is long sec ? sec : 0;
    }
}

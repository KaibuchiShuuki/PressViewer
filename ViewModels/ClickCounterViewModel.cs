using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PressViewer.Models;
using PressViewer.Services;
using PressViewer.Services.Interfaces;

namespace PressViewer.ViewModels;

public partial class ClickCounterViewModel : ViewModelBase
{
    private readonly IMouseClickHookService _hookService;
    private readonly IClickDatabaseService _dbService;
    private readonly IConfigurationService _configService;

    [ObservableProperty]
    private int _leftClickCount;

    [ObservableProperty]
    private int _middleClickCount;

    [ObservableProperty]
    private int _rightClickCount;

    [ObservableProperty]
    private bool _isRecording;

    // 今天
    [ObservableProperty]
    private int _leftClickToday;

    [ObservableProperty]
    private int _middleClickToday;

    [ObservableProperty]
    private int _rightClickToday;

    // 日历选中日期及对应点击量
    [ObservableProperty]
    private DateTime _selectedDate = DateTime.Today;

    [ObservableProperty]
    private int _selectedDateLeftCount;

    [ObservableProperty]
    private int _selectedDateMiddleCount;

    [ObservableProperty]
    private int _selectedDateRightCount;

    // ===== 新增：首页用聚合属性 =====
    public int MouseTodayClicks => LeftClickToday + MiddleClickToday + RightClickToday;
    public int MouseTotalClicks => LeftClickCount + MiddleClickCount + RightClickCount;

    public string MouseRecordingStatus => IsRecording ? "记录中" : "已停止";
    public System.Windows.Media.Brush MouseRecordingColor =>
        IsRecording
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)) // 绿色
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9E, 0x9E, 0x9E)); // 灰色

    // =============================

    public ClickCounterViewModel(
        IMouseClickHookService hookService,
        IClickDatabaseService dbService,
        IConfigurationService configService
    )
    {
        _hookService = hookService;
        _dbService = dbService;
        _configService = configService;

        _uiTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _uiTimer.Tick += (_, _) => ApplyPendingClicks();

        // 加载历史总计
        var counts = _dbService.GetClickCounts();
        LeftClickCount = counts["Left"];
        MiddleClickCount = counts["Middle"];
        RightClickCount = counts["Right"];

        RefreshDailyCounts();
        LoadCountsForDate(SelectedDate);

        _hookService.MouseClicked += OnMouseClicked;
        DayRollover.Rolled += OnDayRolled;

        if (_configService.GetRecordingAutoStart())
        {
            StartRecording();
        }
    }

    // 当 IsRecording 变化时，自动通知状态属性
    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(MouseRecordingStatus));
        OnPropertyChanged(nameof(MouseRecordingColor));
    }

    // SelectedDate 变更时自动加载对应日期的点击量
    partial void OnSelectedDateChanged(DateTime value)
    {
        LoadCountsForDate(value);
    }

    private void LoadCountsForDate(DateTime date)
    {
        var dayCounts = _dbService.GetClickCountsByDate(date);
        SelectedDateLeftCount = dayCounts["Left"];
        SelectedDateMiddleCount = dayCounts["Middle"];
        SelectedDateRightCount = dayCounts["Right"];
    }

    public void RefreshDailyCounts()
    {
        var today = _dbService.GetClickCountsByDate(DateTime.Today);
        LeftClickToday = today["Left"];
        MiddleClickToday = today["Middle"];
        RightClickToday = today["Right"];
    }

    private DateTime _lastRefreshDate = DateTime.Today;

    // 钩子线程累积增量，由 150ms 的节流器一次性刷进属性，避免每次点击都动 UI。
    private readonly Dictionary<string, int> _pendingClicks = new();
    private readonly System.Windows.Threading.DispatcherTimer _uiTimer;

    private void OnDayRolled(object? sender, EventArgs e)
    {
        _lastRefreshDate = DateTime.Today;
        RefreshDailyCounts();
        if (SelectedDate.Date == DateTime.Today)
            LoadCountsForDate(DateTime.Today);
        OnPropertyChanged(nameof(MouseTodayClicks));
    }

    private void OnMouseClicked(string button)
    {
        if (!IsRecording)
            return;

        // 钩子回调里只入队，写盘交给后台批量完成，避免阻塞系统输入。
        _dbService.EnqueueClick(new MouseClickRecord { Button = button, ClickTime = DateTime.Now });

        if (DateTime.Today != _lastRefreshDate)
        {
            ApplyPendingClicks();
            _lastRefreshDate = DateTime.Today;
            RefreshDailyCounts();
        }

        _pendingClicks[button] = _pendingClicks.TryGetValue(button, out int pending) ? pending + 1 : 1;
        if (!_uiTimer.IsEnabled)
            _uiTimer.Start();
    }

    /// <summary>把 150ms 内累积的点击一次性写进属性，并只通知一次聚合属性。</summary>
    private void ApplyPendingClicks()
    {
        _uiTimer.Stop();
        if (_pendingClicks.Count == 0)
            return;

        bool todaySelected = SelectedDate.Date == DateTime.Today;
        foreach (var kv in _pendingClicks)
        {
            int delta = kv.Value;
            switch (kv.Key)
            {
                case "Left":
                    LeftClickCount += delta;
                    LeftClickToday += delta;
                    if (todaySelected)
                        SelectedDateLeftCount += delta;
                    break;
                case "Middle":
                    MiddleClickCount += delta;
                    MiddleClickToday += delta;
                    if (todaySelected)
                        SelectedDateMiddleCount += delta;
                    break;
                case "Right":
                    RightClickCount += delta;
                    RightClickToday += delta;
                    if (todaySelected)
                        SelectedDateRightCount += delta;
                    break;
            }
        }
        _pendingClicks.Clear();

        OnPropertyChanged(nameof(MouseTodayClicks));
        OnPropertyChanged(nameof(MouseTotalClicks));
    }

    [RelayCommand]
    private void StartRecording()
    {
        _hookService.Start();
        IsRecording = true;
        _configService.SetRecordingAutoStart(true);
    }

    [RelayCommand]
    private void StopRecording()
    {
        _hookService.Stop();
        IsRecording = false;
        _configService.SetRecordingAutoStart(false);
    }
}

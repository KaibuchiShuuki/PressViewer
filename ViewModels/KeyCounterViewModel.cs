using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PressViewer.Services;
using PressViewer.Services.Interfaces;
using WpfApplication = System.Windows.Application;

namespace PressViewer.ViewModels;

public partial class KeyCounterViewModel : ViewModelBase
{
    private readonly IKeyboardHookService _hookService;
    private readonly IKeyDatabaseService _dbService;
    private readonly IConfigurationService _configService;
    private DateTime _currentDate = DateTime.Today;

    // 钩子线程累积增量，由 150ms 的节流器一次性刷进集合，避免每个按键都动 UI。
    private readonly Dictionary<string, int> _pendingKeys = new();
    private readonly System.Windows.Threading.DispatcherTimer _uiTimer;

    // 总计
    public ObservableCollection<KeyCountItem> KeyCounts { get; } = new();

    // 今天
    public ObservableCollection<KeyCountItem> TodayKeyCounts { get; } = new();

    // 昨天
    public ObservableCollection<KeyCountItem> YesterdayKeyCounts { get; } = new();

    // 前天
    public ObservableCollection<KeyCountItem> DayBeforeYesterdayKeyCounts { get; } = new();

    // 任意一天
    public ObservableCollection<KeyCountItem> SelectedDateKeyCounts { get; } = new();

    [ObservableProperty]
    private DateTime? _selectedDate = DateTime.Today;

    partial void OnSelectedDateChanged(DateTime? value) => LoadSelectedDate();

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private int _selectedTabIndex;

    /// <summary>0 = 默认顺序（按按键名），1 = 按次数从多到少。四个标签页共用。</summary>
    [ObservableProperty]
    private int _sortModeIndex;

    public event Action<int>? SortModeChanged;

    partial void OnSortModeIndexChanged(int value) => SortModeChanged?.Invoke(value);

    // ===== 新增：首页用聚合属性 =====
    public int KeyTodayPresses => TodayKeyCounts.Sum(item => item.Count);
    public int KeyTotalPresses => KeyCounts.Sum(item => item.Count);

    public string KeyRecordingStatus => IsRecording ? "记录中" : "已停止";
    public System.Windows.Media.Brush KeyRecordingColor =>
        IsRecording
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)) // 绿色
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9E, 0x9E, 0x9E)); // 灰色

    // =============================

    public KeyCounterViewModel(
        IKeyboardHookService hookService,
        IKeyDatabaseService dbService,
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
        _uiTimer.Tick += (_, _) => ApplyPendingKeys();

        _hookService.KeyPressed += OnKeyPressed;
        DayRollover.Rolled += OnDayRolled;

        LoadAllCounts();
        LoadSelectedDate();

        if (_configService.GetKeyRecordingAutoStart())
        {
            StartRecording();
        }
    }

    // IsRecording 变化时通知状态属性
    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(KeyRecordingStatus));
        OnPropertyChanged(nameof(KeyRecordingColor));
    }

    private void OnKeyPressed(string key)
    {
        // 钩子回调里只入队，写盘交给后台批量完成，避免阻塞系统输入。
        _dbService.EnqueueKeyPress(new Models.KeyPressRecord { Key = key, PressTime = DateTime.Now });

        DateTime today = DateTime.Today;
        if (today > _currentDate)
        {
            _currentDate = today;
            LoadAllCounts();
            return;
        }

        _pendingKeys[key] = _pendingKeys.TryGetValue(key, out int pending) ? pending + 1 : 1;
        if (!_uiTimer.IsEnabled)
            _uiTimer.Start();
    }

    /// <summary>把 150ms 内累积的按键一次性写进集合，并只通知一次聚合属性。</summary>
    private void ApplyPendingKeys()
    {
        _uiTimer.Stop();
        if (_pendingKeys.Count == 0)
            return;

        bool todaySelected = SelectedDate?.Date == DateTime.Today;
        foreach (var kv in _pendingKeys)
        {
            AddTo(KeyCounts, kv.Key, kv.Value);
            AddTo(TodayKeyCounts, kv.Key, kv.Value);
            if (todaySelected)
                AddTo(SelectedDateKeyCounts, kv.Key, kv.Value);
        }
        _pendingKeys.Clear();

        OnPropertyChanged(nameof(KeyTodayPresses));
        OnPropertyChanged(nameof(KeyTotalPresses));
    }

    private static void AddTo(ObservableCollection<KeyCountItem> collection, string key, int delta)
    {
        var item = collection.FirstOrDefault(x => x.Key == key);
        if (item != null)
            item.Count += delta;
        else
            collection.Add(new KeyCountItem { Key = key, Count = delta });
    }

    private void OnDayRolled(object? sender, EventArgs e)
    {
        _currentDate = DateTime.Today;
        LoadAllCounts();
        if (SelectedDate?.Date == DateTime.Today)
            LoadSelectedDate();
    }

    private void LoadSelectedDate()
    {
        var date = (SelectedDate ?? DateTime.Today).Date;
        var dict = _dbService.GetKeyCounts(date, date.AddDays(1));

        WpfApplication.Current.Dispatcher.Invoke(() =>
        {
            SelectedDateKeyCounts.Clear();
            foreach (var kv in dict.OrderByDescending(x => x.Value))
                SelectedDateKeyCounts.Add(new KeyCountItem { Key = kv.Key, Count = kv.Value });
        });
    }

    private void UpdateCollection(ObservableCollection<KeyCountItem> collection, string key)
    {
        var item = collection.FirstOrDefault(x => x.Key == key);
        if (item != null)
            item.Count++;
        else
            collection.Add(new KeyCountItem { Key = key, Count = 1 });
    }

    private void LoadAllCounts()
    {
        WpfApplication.Current.Dispatcher.Invoke(() =>
        {
            // 总计
            var totalDict = _dbService.GetKeyCounts();
            KeyCounts.Clear();
            foreach (var kv in totalDict.OrderByDescending(x => x.Value))
                KeyCounts.Add(new KeyCountItem { Key = kv.Key, Count = kv.Value });

            // 今天
            var todayDict = _dbService.GetKeyCounts(DateTime.Today, DateTime.Today.AddDays(1));
            TodayKeyCounts.Clear();
            foreach (var kv in todayDict.OrderByDescending(x => x.Value))
                TodayKeyCounts.Add(new KeyCountItem { Key = kv.Key, Count = kv.Value });

            // 昨天
            var yesterdayDict = _dbService.GetKeyCounts(DateTime.Today.AddDays(-1), DateTime.Today);
            YesterdayKeyCounts.Clear();
            foreach (var kv in yesterdayDict.OrderByDescending(x => x.Value))
                YesterdayKeyCounts.Add(new KeyCountItem { Key = kv.Key, Count = kv.Value });

            // 前天
            var dayBeforeDict = _dbService.GetKeyCounts(
                DateTime.Today.AddDays(-2),
                DateTime.Today.AddDays(-1)
            );
            DayBeforeYesterdayKeyCounts.Clear();
            foreach (var kv in dayBeforeDict.OrderByDescending(x => x.Value))
                DayBeforeYesterdayKeyCounts.Add(
                    new KeyCountItem { Key = kv.Key, Count = kv.Value }
                );

            // 通知聚合属性更新
            OnPropertyChanged(nameof(KeyTodayPresses));
            OnPropertyChanged(nameof(KeyTotalPresses));
        });
    }

    [RelayCommand]
    private void StartRecording()
    {
        _hookService.Start();
        IsRecording = true;
        _configService.SetKeyRecordingAutoStart(true);
    }

    [RelayCommand]
    private void StopRecording()
    {
        _hookService.Stop();
        IsRecording = false;
        _configService.SetKeyRecordingAutoStart(false);
    }

    [RelayCommand]
    private void RefreshData()
    {
        _currentDate = DateTime.Today;
        LoadAllCounts();
    }
}

// 辅助类，用于绑定
public partial class KeyCountItem : ObservableObject
{
    private int _count;
    public string Key { get; set; } = string.Empty;

    public int Length => Key?.Length ?? 0; // 用于排序

    public int Count
    {
        get => _count;
        set => SetProperty(ref _count, value);
    }
}

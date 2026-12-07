using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PressViewer.Services;
using PressViewer.Views;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace PressViewer.ViewModels;

/// <summary>已选按键的标签（带自己的颜色）。</summary>
public sealed class TrendChip
{
    public required KeyRef Key { get; init; }

    public required Brush Brush { get; init; }

    public string Label => Key.Label;
}

/// <summary>折线图上的一条线。</summary>
public sealed class TrendSeries
{
    public required KeyRef Key { get; init; }

    /// <summary>每个桶的次数；null 表示这一格还没来到（比如今天的未来小时），不画。</summary>
    public required int?[] Values { get; init; }

    /// <summary>同一组数据从范围起点累加到当前桶的次数，同样是单调递增。</summary>
    public required int?[] Cumulative { get; init; }

    public required Color Color { get; init; }

    /// <summary>和这条线同色的画刷，左侧列表的色块与描边用它。</summary>
    public required Brush Brush { get; init; }

    public string Label => Key.Label;

    /// <summary>来源标签：键盘 / 鼠标 / 手柄。重名按键靠它区分。</summary>
    public string SourceLabel =>
        Key.Source switch
        {
            InputSource.Mouse => "鼠标",
            InputSource.Gamepad => "手柄",
            _ => "键盘",
        };

    public int Total => Values.Where(v => v.HasValue).Sum(v => v!.Value);

    public string TotalText => $"共 {NumberFormatService.Format(Total)} 次";
}

/// <summary>
/// 按键趋势页：选若干按键，看它们的次数随时间怎么分布。
/// 单日按小时分成 24 档（今天只画到当前小时），多天按天分桶。
/// </summary>
public partial class KeyTrendViewModel : ViewModelBase
{
    public const int ModeToday = 0;
    public const int ModeYesterday = 1;
    public const int ModeLast7 = 2;
    public const int ModeLast30 = 3;
    public const int ModeCustom = 4;

    /// <summary>同时最多比较几条线，再多颜色就开始接近了。</summary>
    public const int MaxSeries = 8;

    private readonly KeyCounterViewModel _keyVm;
    private readonly ClickCounterViewModel _clickVm;
    private readonly GamepadCounterViewModel _gamepadVm;
    private readonly DispatcherTimer _debounce;

    public IReadOnlyList<string> RangeOptions { get; } =
        new[] { "今天", "昨天", "近七天", "近三十天", "自定义…" };

    /// <summary>折线的两种看法：每格新增次数，或从范围起点累加的次数。</summary>
    public IReadOnlyList<string> ViewOptions { get; } = new[] { "分布", "累计" };

    [ObservableProperty]
    private int _viewIndex;

    public bool IsCumulative => ViewIndex == 1;

    partial void OnViewIndexChanged(int value) => OnPropertyChanged(nameof(IsCumulative));

    /// <summary>已选按键，顺序即配色顺序（第一条是主题色）。</summary>
    public ObservableCollection<KeyRef> SelectedKeys { get; } = new();

    /// <summary>已选按键的标签条（带颜色），供界面上的小 chip 用。</summary>
    public ObservableCollection<TrendChip> Chips { get; } = new();

    public ObservableCollection<TrendSeries> Series { get; } = new();

    /// <summary>X 轴每个桶的短标签。</summary>
    public ObservableCollection<string> BucketLabels { get; } = new();

    [ObservableProperty]
    private int _modeIndex;

    [ObservableProperty]
    private bool _isCustomMode;

    [ObservableProperty]
    private DateTime? _startDate = DateTime.Today.AddDays(-6);

    [ObservableProperty]
    private DateTime? _endDate = DateTime.Today;

    [ObservableProperty]
    private bool _isPickerOpen;

    [ObservableProperty]
    private string _rangeLabel = "今天";

    [ObservableProperty]
    private string _bucketHint = "按小时 · 24 档";

    [ObservableProperty]
    private string _summaryText = "还没选按键";

    [ObservableProperty]
    private bool _hasData;

    [ObservableProperty]
    private bool _isHourly = true;

    /// <summary>选择面板里三张图的数据源（和热力图用的是同一份计数）。</summary>
    public IEnumerable<KeyCountItem> PickerKeys => _keyVm.KeyCounts;

    public ObservableCollection<KeyCountItem> PickerMouse { get; } = new()
    {
        new KeyCountItem { Key = "Left" },
        new KeyCountItem { Key = "Middle" },
        new KeyCountItem { Key = "Right" },
    };

    public ObservableCollection<KeyCountItem> PickerGamepad => _gamepadVm.GamepadCounts;

    /// <summary>选择面板里高亮的按键 id（换新实例时三张图会重绘）。</summary>
    [ObservableProperty]
    private string[] _pickerSelectedIds = Array.Empty<string>();

    /// <summary>最近一次查询用的桶数量，视图据此画网格。</summary>
    public int BucketCount => BucketLabels.Count;

    public KeyTrendViewModel(
        KeyCounterViewModel keyVm,
        ClickCounterViewModel clickVm,
        GamepadCounterViewModel gamepadVm
    )
    {
        _keyVm = keyVm;
        _clickVm = clickVm;
        _gamepadVm = gamepadVm;

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Rebuild();
        };

        _keyVm.PropertyChanged += (_, e) => OnSourceChanged(e.PropertyName);
        _clickVm.PropertyChanged += (_, e) => OnSourceChanged(e.PropertyName);
        _gamepadVm.PropertyChanged += (_, e) => OnSourceChanged(e.PropertyName);
        ThemeService.Changed += () =>
        {
            BuildSeries();
            OnPropertyChanged(nameof(BucketCount));
        };

        Refresh();
    }

    private static readonly string[] KeyboardWatch =
    {
        nameof(KeyCounterViewModel.KeyCounts),
        nameof(KeyCounterViewModel.TodayKeyCounts),
    };

    private void OnSourceChanged(string? property)
    {
        if (property is null)
            return;

        bool relevant = property switch
        {
            nameof(ClickCounterViewModel.LeftClickToday)
            or nameof(ClickCounterViewModel.MiddleClickToday)
            or nameof(ClickCounterViewModel.RightClickToday)
            or nameof(ClickCounterViewModel.LeftClickCount)
            or nameof(ClickCounterViewModel.MiddleClickCount)
            or nameof(ClickCounterViewModel.RightClickCount) => true,
            nameof(GamepadCounterViewModel.GamepadTodayPresses)
            or nameof(GamepadCounterViewModel.GamepadTotalPresses) => true,
            _ => KeyboardWatch.Contains(property),
        };

        // 只有「今天」这一档需要跟着实时记录滚动，其它范围改不了
        if (!relevant || ModeIndex != ModeToday)
            return;

        _debounce.Stop();
        _debounce.Start();
    }

    partial void OnModeIndexChanged(int value)
    {
        IsCustomMode = value == ModeCustom;
        Refresh();
    }

    public void ApplyCustomRange()
    {
        if (StartDate is DateTime s && EndDate is DateTime e && e.Date < s.Date)
        {
            (StartDate, EndDate) = (e.Date, s.Date);
        }

        ModeIndex = ModeCustom;
        Refresh();
    }

    public void Refresh()
    {
        SyncPickerCounts();
        (RangeLabel, BucketHint) = DescribeRange();
        Rebuild();
    }

    /// <summary>面板里的鼠标三键要显示各自的累计次数，否则永远是 0。</summary>
    private void SyncPickerCounts()
    {
        PickerMouse[0].Count = _clickVm.LeftClickCount;
        PickerMouse[1].Count = _clickVm.MiddleClickCount;
        PickerMouse[2].Count = _clickVm.RightClickCount;
    }

    private (string Label, string Hint) DescribeRange()
    {
        switch (ModeIndex)
        {
            case ModeToday:
                return ("今天", "按小时 · 24 档");
            case ModeYesterday:
                return ("昨天", "按小时 · 24 档");
            case ModeLast7:
                return ("近七天", "按天");
            case ModeLast30:
                return ("近三十天", "按天");
            default:
                if (StartDate is DateTime s && EndDate is DateTime e)
                {
                    int days = Math.Abs((e.Date - s.Date).Days) + 1;
                    return (
                        days == 1 ? $"{s:yyyy-MM-dd}" : $"{s:yyyy-MM-dd} ~ {e:yyyy-MM-dd}",
                        days switch
                        {
                            1 => "按小时 · 24 档",
                            <= 3 => $"按小时 · {days * 24} 档",
                            _ => "按天",
                        }
                    );
                }
                return ("自定义范围", "按天");
        }
    }

    private (DateTime From, DateTime To, TrendBucket Bucket) CurrentRange()
    {
        var today = DateTime.Today;
        switch (ModeIndex)
        {
            case ModeToday:
                return (today, today.AddDays(1), TrendBucket.Hour);
            case ModeYesterday:
                return (today.AddDays(-1), today, TrendBucket.Hour);
            case ModeLast7:
                return (today.AddDays(-6), today.AddDays(1), TrendBucket.Day);
            case ModeLast30:
                return (today.AddDays(-29), today.AddDays(1), TrendBucket.Day);
            default:
                var s = (StartDate ?? today).Date;
                var e = (EndDate ?? today).Date;
                // 1~3 天不压成两三个点，按小时展开成 24 / 48 / 72 档
                return Math.Abs((e - s).Days) <= 2
                    ? (s, e.AddDays(1), TrendBucket.Hour)
                    : (s, e.AddDays(1), TrendBucket.Day);
        }
    }

    private void Rebuild()
    {
        var (from, to, bucket) = CurrentRange();

        BucketLabels.Clear();
        var starts = new List<DateTime>();
        if (bucket == TrendBucket.Hour)
        {
            // 跨天的小时档要带上日期，否则 0~23 会重复一整轮
            bool multiDay = from.Date != to.AddTicks(-1).Date;
            for (var t = from; t < to; t = t.AddHours(1))
            {
                starts.Add(t);
                BucketLabels.Add(multiDay ? t.ToString("MM-dd HH") : t.Hour.ToString("0"));
            }
        }
        else
        {
            for (var t = from.Date; t < to.Date; t = t.AddDays(1))
            {
                starts.Add(t);
                BucketLabels.Add(t.ToString("MM-dd"));
            }
        }

        var now = DateTime.Now;
        var queries = SelectedKeys.ToList();
        var data =
            queries.Count == 0
                ? new Dictionary<string, Dictionary<DateTime, int>>(StringComparer.Ordinal)
                : InputHistoryService.Query(queries, from, to, bucket);

        _pendingStarts = starts;
        _pendingBucket = bucket;
        _pendingNow = now;
        _pendingData = data;
        IsHourly = bucket == TrendBucket.Hour;
        BuildSeries();

        OnPropertyChanged(nameof(BucketCount));
        HasData = Series.Any(s => s.Total > 0);
        SummaryText =
            queries.Count == 0
                ? "还没选按键"
                : HasData
                    ? $"{queries.Count} 个按键 · 合计 {NumberFormatService.Format(Series.Sum(s => s.Total))} 次"
                    : "这段时间没有记录";
    }

    private List<DateTime> _pendingStarts = new();

    private TrendBucket _pendingBucket;

    private DateTime _pendingNow;

    private Dictionary<string, Dictionary<DateTime, int>> _pendingData = new(StringComparer.Ordinal);

    private void BuildSeries()
    {
        Series.Clear();
        Chips.Clear();
        bool dark = ThemeService.IsDark;

        for (int i = 0; i < SelectedKeys.Count; i++)
        {
            var key = SelectedKeys[i];
            var color = TrendPalette.For(i, dark);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Chips.Add(new TrendChip { Key = key, Brush = brush });

            var seriesData = _pendingData.TryGetValue(key.Token, out var map)
                ? map
                : new Dictionary<DateTime, int>();

            var values = new int?[_pendingStarts.Count];
            var cumulative = new int?[_pendingStarts.Count];
            int running = 0;
            for (int b = 0; b < _pendingStarts.Count; b++)
            {
                var start = _pendingStarts[b];
                // 今天还没到的整点不画（右侧留白，避免看起来像断崖下跌）
                bool future =
                    _pendingBucket == TrendBucket.Hour
                    && start.Date == _pendingNow.Date
                    && start > _pendingNow;

                values[b] = future ? null : seriesData.GetValueOrDefault(start);
                if (values[b].HasValue)
                {
                    running += values[b]!.Value;
                    cumulative[b] = running;
                }
            }

            Series.Add(
                new TrendSeries
                {
                    Key = key,
                    Values = values,
                    Cumulative = cumulative,
                    Color = color,
                    Brush = brush,
                }
            );
        }

        // 面板按「来源:键名」比对，键盘 A 与手柄 A 才不会被当成同一个
        PickerSelectedIds = SelectedKeys.Select(k => k.Token).ToArray();
    }

    [RelayCommand]
    private void OpenPicker() => IsPickerOpen = true;

    [RelayCommand]
    private void ClosePicker() => IsPickerOpen = false;

    [RelayCommand]
    private void RemoveKey(KeyRef? key)
    {
        if (key is null)
            return;
        SelectedKeys.Remove(key);
        Refresh();
    }

    [RelayCommand]
    private void ClearKeys()
    {
        if (SelectedKeys.Count == 0)
            return;
        SelectedKeys.Clear();
        Refresh();
    }

    /// <summary>点一下加入/移出（再点一次即取消）。</summary>
    public void ToggleKey(KeyRef key)
    {
        var existing = SelectedKeys.FirstOrDefault(k => k.Token == key.Token);
        if (existing is not null)
            SelectedKeys.Remove(existing);
        else if (SelectedKeys.Count < MaxSeries)
            SelectedKeys.Add(key);

        Refresh();
    }

    public bool IsSelected(KeyRef key) => SelectedKeys.Any(k => k.Token == key.Token);

    /// <summary>从热力图点进来：确保这个键在图上并切到趋势页。</summary>
    public void ShowKey(KeyRef key)
    {
        var existing = SelectedKeys.FirstOrDefault(k => k.Token == key.Token);
        if (existing is null && SelectedKeys.Count < MaxSeries)
            SelectedKeys.Add(key);
        else if (existing is not null)
            SelectedKeys.Remove(existing);
        else
            return;

        Refresh();
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PressViewer.Services;
using PressViewer.Services.Interfaces;

namespace PressViewer.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IConfigurationService _config;
    private readonly IStartupService _startup;

    public IReadOnlyList<ThemePalette> Themes => ThemeService.Palettes;

    [ObservableProperty]
    private ThemePalette? _selectedTheme;

    partial void OnSelectedThemeChanged(ThemePalette? value)
    {
        if (value is null)
            return;
        ThemeService.Apply(value.Name, IsDarkMode);
        _config.SetTheme(value.Name);
    }

    [ObservableProperty]
    private bool _isDarkMode;

    partial void OnIsDarkModeChanged(bool value)
    {
        ThemeService.Apply(SelectedTheme?.Name ?? _config.GetTheme(), value);
        _config.SetDarkMode(value);
    }

    [ObservableProperty]
    private bool _isStartWithWindows;

    partial void OnIsStartWithWindowsChanged(bool value) => _startup.SetAutoStart(value);

    /// <summary>0 = 最小化到托盘，1 = 直接退出。</summary>
    [ObservableProperty]
    private int _closeActionIndex;

    partial void OnCloseActionIndexChanged(int value) =>
        _config.SetCloseAction(value == 1 ? "Exit" : "Minimize");

    [ObservableProperty]
    private bool _isAutoStartMonitoring;

    partial void OnIsAutoStartMonitoringChanged(bool value)
    {
        _config.SetAutoStartMonitoring(value);
        // 总开关同时落到三个具体采集项上，下次启动按这个状态决定是否装钩子
        _config.SetRecordingAutoStart(value);
        _config.SetKeyRecordingAutoStart(value);
        _config.SetGamepadRecordingAutoStart(value);
    }

    /// <summary>会话事件保留天数，0 = 永久保留。</summary>
    private static readonly int[] RetentionDays = [7, 14, 30, 90, 0];

    [ObservableProperty]
    private int _sessionEventRetentionIndex;

    partial void OnSessionEventRetentionIndexChanged(int value)
    {
        if (value >= 0 && value < RetentionDays.Length)
            _config.SetSessionEventRetentionDays(RetentionDays[value]);
    }

    public string DataFolder => AppDataPathHelper.GetAppDataFolder();
    public string VersionText => AppVersion.Display;

    /// <summary>压缩功能的说明 / 结果文案。</summary>
    [ObservableProperty]
    private string _compactionStatus = "还没压缩过。";

    /// <summary>当前占用与压缩后的预估体积。</summary>
    [ObservableProperty]
    private string _compactionEstimateText = "正在统计…";

    [ObservableProperty]
    private bool _isCompacting;

    public SettingsViewModel(IConfigurationService config, IStartupService startup)
    {
        _config = config;
        _startup = startup;

        // 直接写字段：走属性 setter 会在每次打开设置页时回写一遍配置
        _selectedTheme =
            System.Linq.Enumerable.FirstOrDefault(
                ThemeService.Palettes,
                p => p.Name == config.GetTheme()
            ) ?? ThemeService.Palettes[0];
        _isDarkMode = config.GetDarkMode();
        _isStartWithWindows = _startup.IsStartWithWindowsEnabled();
        _closeActionIndex = string.Equals(config.GetCloseAction(), "Exit", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;
        _isAutoStartMonitoring = config.GetAutoStartMonitoring();
        _sessionEventRetentionIndex = Math.Max(0, Array.IndexOf(RetentionDays, config.GetSessionEventRetentionDays()));

        // 体积统计要扫三个库，放后台，别卡住设置页出现
        RefreshEstimateInBackground();
    }

    private void RefreshEstimateInBackground()
    {
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var estimate = DataCompactionService.Estimate();
                var app = System.Windows.Application.Current;
                if (app is null)
                    return;
                app.Dispatcher.BeginInvoke(() => CompactionEstimateText = estimate.Text);
            }
            catch (Exception ex)
            {
                var app = System.Windows.Application.Current;
                app?.Dispatcher.BeginInvoke(() => CompactionEstimateText = "统计失败：" + ex.Message);
            }
        });
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(DataFolder);

    [RelayCommand]
    private async System.Threading.Tasks.Task CompactHistoryAsync()
    {
        if (IsCompacting)
            return;

        var answer = System.Windows.MessageBox.Show(
            "将把今天之前的按键明细合并为按小时汇总：\n\n"
                + "• 只保留「某天某个键在几点按了几次」，具体到秒的时间不再保存\n"
                + "• 各项统计、热力图与趋势图的次数不受影响\n"
                + "• 已经压缩过的日期不会重复处理\n\n"
                + "是否继续？",
            "压缩历史数据",
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Question
        );
        if (answer != System.Windows.MessageBoxResult.OK)
            return;

        IsCompacting = true;
        CompactionStatus = "正在压缩…";
        try
        {
            var result = await System.Threading.Tasks.Task.Run(() =>
                DataCompactionService.Compact(msg =>
                {
                    var app = System.Windows.Application.Current;
                    if (app is null)
                        return;
                    app.Dispatcher.BeginInvoke(() => CompactionStatus = msg);
                })
            );

            CompactionStatus = result.HasChanges
                ? $"已压缩 {result.DaysCompacted} 天，合并 {result.RecordsRemoved:N0} 条明细；"
                    + $"数据文件 {FormatSize(result.BytesBefore)} → {FormatSize(result.BytesAfter)}"
                    + $"（省了 {FormatSize(result.BytesSaved)}）。"
                : result.Message;

            var estimate = DataCompactionService.Estimate();
            CompactionEstimateText = estimate.Text;
        }
        catch (Exception ex)
        {
            CompactionStatus = "压缩失败：" + ex.Message;
        }
        finally
        {
            IsCompacting = false;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / 1024d / 1024 / 1024:0.##} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / 1024d / 1024:0.##} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024d:0.#} KB";
        return $"{bytes} B";
    }

    /// <summary>创建桌面快捷方式的结果文案。</summary>
    [ObservableProperty]
    private string _shortcutStatus =
        "在桌面放一个带图标的快捷方式，双击直接打开界面（程序需要管理员权限，会照常提权）。";

    /// <summary>
    /// 生成桌面快捷方式。
    ///
    /// 快捷方式的目标不直接写 PressViewer.exe：那个 exe 的 manifest 是 requireAdministrator，
    /// Explorer 会给这种目标叠一层 UAC 盾徽。改成写 powershell.exe（隐藏窗口）再由它
    /// Start-Process -Verb RunAs 拉起主程序，目标本身不要求提权，图标就干净了。
    /// </summary>
    [RelayCommand]
    private void CreateDesktopShortcut()
    {
        try
        {
            string? desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop))
            {
                ShortcutStatus = "找不到桌面目录，创建失败。";
                return;
            }

            string exe =
                Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? string.Empty;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                ShortcutStatus = "找不到程序自身的位置，创建失败。";
                return;
            }

            string linkPath = Path.Combine(desktop, "PressViewer.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                ShortcutStatus = "系统缺少 WScript.Shell，创建失败。";
                return;
            }

            // 先删旧的：Explorer 会把 .lnk 的图标缓存下来，直接覆盖会继续显示上一次的图标
            if (File.Exists(linkPath))
                File.Delete(linkPath);

            string powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"
            );
            // 单引号里再嵌一层单引号，PowerShell 用 '' 转义
            string escapedExe = exe.Replace("'", "''");
            string arguments =
                "-NoProfile -WindowStyle Hidden -Command \"Start-Process -FilePath '"
                + escapedExe
                + "' -Verb RunAs\"";

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = File.Exists(powershell) ? powershell : exe;
            shortcut.Arguments = File.Exists(powershell) ? arguments : string.Empty;
            shortcut.WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty;
            shortcut.IconLocation = exe + ",0";
            shortcut.Description = "PressViewer — 输入与使用统计";
            shortcut.WindowStyle = 1;
            shortcut.Save();

            // 再通知外壳刷新关联图标，否则资源管理器还会沿用缓存里的旧图标
            NotifyShellIconChanged();

            ShortcutStatus = File.Exists(linkPath)
                ? "已在桌面创建快捷方式。"
                : "创建失败，桌面上没有生成文件。";
            Serilog.Log.Information("桌面快捷方式：{0} → {1}", linkPath, ShortcutStatus);
        }
        catch (Exception ex)
        {
            ShortcutStatus = "创建失败：" + ex.Message;
            Serilog.Log.Error(ex, "创建桌面快捷方式失败");
        }
    }

    [RelayCommand]
    private void OpenLogFolder() => OpenFolder(Path.Combine(DataFolder, "logs"));

    /// <summary>让资源管理器重新读一遍快捷方式图标（否则显示的还是缓存里那张）。</summary>
    private static void NotifyShellIconChanged()
    {
        try
        {
            // SHCNE_ASSOCCHANGED = 0x08000000，SHCNF_IDLIST = 0
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // 刷新失败不影响快捷方式本身
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // 打不开资源管理器不算错误
        }
    }
}

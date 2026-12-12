# PressViewer 开发与发布约定

这个文件是给后续维护者（包括 AI 助手）看的提醒清单。

## 数据与日志位置

- 程序的数据目录是**程序目录下的 `data/`**（例如 `D:\soft\PressViewer\app\data`），不再写 `%APPDATA%`。
- 里面包含 `key_data.db`、`click_data.db`、`gamepad_data.db`、`app_usage.db`、`appsettings.json`、`logs/`。
- 电脑使用统计由系统服务 `XAssistant.UsageTracker` 产出，数据在 `D:\soft\PressViewer\service\data\`。

### 三个按键库的表结构

每个库都有「明细 + 按小时汇总 + 按天汇总 + 压缩标记」四张表：

- `KeyPressRecords(Key, PressTime)` / `ClickRecords(Button, ClickTime)` / `GamepadPressRecords(Button, PressTime)`：每条按键一行，时间用 `DateTime.ToString("o")`。
- `KeyPressHourly` / `ClickHourly` / `GamepadPressHourly`：`(键, Day, Hour, Count)`，`Day` 是 `yyyy-MM-dd`、`Hour` 是 0–23，主键 `(键, Day, Hour)`。**这是 1.1.3 起的压缩目标表。**
- `KeyPressDaily` / `ClickDaily` / `GamepadPressDaily`：`(键, Day, Count)`，主键 `(键, Day)`。旧版按天压缩留下的表，`DataCompactionService.MigrateDailyToHourly` 会把它们摊平进小时表再删掉。
- `CompactedDays(Day, CompactedAt)`：已压缩过的日期，用来跳过重复扫描。

统计查询必须把「明细 + 小时 + 天」三张表合起来算，`KeyDatabaseService.GetKeyCounts`、`ClickDatabaseService.GetClickCounts`、`GamepadDatabaseService.GetPressCounts` 都是这么写的。按天分组一律用 `substr(PressTime, 1, 10)`、按小时用 `substr(PressTime, 1, 13)`（字符串前缀就是本地日期/小时），不要用 SQLite 的 `date()`——ISO 8601 带时区偏移时它按 UTC 折算，会和界面上的「今天」错开。

压缩入口是设置页「数据」卡的按钮，实现见 `Services/DataCompactionService.cs`：只处理今天之前的日期，按 `(键, 天, 小时)` 汇总，压完 VACUUM 回收空间；`Estimate()` 给出「当前大小 → 压缩后预估」，供设置页显示。旧的天表迁移用的 `HourlyBucket.Spread` 会把一天的量摊到 08:00–23:59 这 16 个小时上，总量不变。

## 运行权限（1.1.2 起）

- `app.manifest` 里写的是 `requestedExecutionLevel level="requireAdministrator"`。**不要改回 asInvoker**：低层键鼠钩子（`WH_KEYBOARD_LL` / `WH_MOUSE_LL`）受 UIPI 限制，普通权限进程收不到更高权限进程的输入，而《绝区零》《原神》这类游戏的可执行文件自身就是 `requireAdministrator`，不提权就完全记录不到游戏内的按键。
- 因为主程序要管理员权限，登录计划任务必须用**最高权限**（`StartupService.RunLevelHighest = 1`）。若任务仍是普通权限，登录拉起时会被 UAC 拦住，表现为"开机后没有程序在跑"。`StartupService.EnsureHighestPrivilegeTask()` 会在启动时检查并原地升级旧任务。
- 手动双击 exe 会弹一次 UAC，这是提权的固有代价；走计划任务自启不弹。
- **桌面快捷方式不带 UAC 盾徽的办法**：`SettingsViewModel.CreateDesktopShortcut` 把快捷方式的目标写成 `powershell.exe`（`-WindowStyle Hidden`），参数是 `Start-Process -FilePath '<exe>' -Verb RunAs`，图标仍取 `exe,0`。Explorer 的盾徽是按"目标文件的 manifest"叠的，目标不是提权 exe 就不会画盾。**不要**图省事把 TargetPath 直接写成 PressViewer.exe，那样盾徽会回来。
- **快捷方式图标会沿用缓存**：换过 `app-icon.ico` 之后，重新点按钮如果还显示旧图标，是 Explorer 缓存了 `.lnk` 的图标。代码里已经先删旧 `.lnk` 再建、保存后调 `SHChangeNotify(SHCNE_ASSOCCHANGED)`，新版本会自动刷新；手工排查时可以 `ie4uinit.exe -show` 清一遍图标缓存。
- 排查"游戏里记录不到"时先看 exe 的清单：`[Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($exe))` 里搜 `requestedExecutionLevel`。

## 更新日志话术（核心原则）

- 每条只写到**功能层级 / 问题类别**：一句话说清「改了什么」，不展开实现细节、不写根因分析、不写「总体：具体」这种复合句。
- 同一类的琐碎修复合并成一条；版本还没正式发布前，后续补的东西并回同一个版本号，不提前开新版本（1.1.5 / 1.1.6 曾并回 1.1.4）。
- 版本节按 `### 新增` / `### 变更` / `### 修复` 分节，每条一个短句。参照 1.1.4 与 1.1.5：像「修复部分按键无法被侦测的问题。」「修复电脑使用时长把空闲、睡眠与合盖时间也计入的问题。」这种粒度就够，不要写成发布说明。
- GitHub Release 正文与 `CHANGELOG.md` 用同一套措辞，不要一边精简一边展开。

## 测试产物清理（核心原则）

- 验证用的截图、录屏、临时脚本、调试数据库与日志，一律只放在 `D:\DSH\temp` 这类工作目录，**用完立即删除**，不落到项目目录、仓库、桌面。
- 每次任务收尾都检查一遍：`git status --short` 里不能有截图与临时文件；`D:\soft\PressViewer` 及其子目录里不应残留 `*-shot.png`、`*.tmp`、测试脚本。
- 需要给用户看的截图放 `D:\DSH` 并保持可辨的名字，看完随任务一起清掉；只有需要长期对照的设计稿才进 `designs/`（且已在 `.gitignore` 里）。

## 上传 GitHub 前必须确认

1. **不要提交任何个人数据**：排除 `app/data/`、`service/data/`、`*.db`、`*.db-wal`、`*.db-shm`、`*.bak`、`logs/`。
2. 仓库里只放 `src/`、`assets/`（logo 与图标）、README、CHANGELOG、LICENSE、构建脚本。
3. 提交前跑一次：

   ```powershell
   git status --short
   ```

   确认没有数据库、日志、截图混进来。

4. 截图、设计稿与临时发布目录不要放进仓库：`designs/`、`*-shot.png`、`*-publish*/`、`pv-*`、`q-*` 都已写进 `.gitignore`，本地留着方便对照，但不入库。
5. 发布二进制走 GitHub Releases：直接跑 `tools\release.ps1`（publish 主程序与服务 → 打包 `PressViewer-<版本>-win-x64.zip` → 创建 Release 并上传），脚本从 `git credential fill` 取 token，正文按 UTF-8 字节数组提交，不会有中文乱码。也可以手工打包，规则是：从 `app/` 取，排除 `data/` 与 `*.pdb`，zip 内顶层是 `PressViewer/` 目录；上传后回读 release 确认中文正文没有乱码。
6. 发布前先退出正在运行的 PressViewer，否则 `app/PressViewer.dll` 被占用，publish 会失败（程序以管理员权限运行，普通权限结束不掉）。

## 构建与发布

```powershell
$env:DOTNET_ROOT='D:\soft\dotnet10'
& 'D:\soft\dotnet10\dotnet.exe' publish 'D:\soft\PressViewer\src\PressViewer.csproj' `
  -c Release -r win-x64 --self-contained true `
  -p:IncludeLocalModules=false -o 'D:\soft\PressViewer\app'
```

- 主程序 `net10.0-windows`，同时启用 WPF 与 WinForms，因此 `Color`、`UserControl`、`Point`、`Rectangle`、`Binding`、`Timer` 等类型需要 `using` 别名消歧。
- 服务项目 `src/XAssistant.Service` 被主项目排除，要单独 `dotnet publish` 到 `service/`；服务名仍是 `XAssistant.UsageTracker`，改名会破坏已安装的服务。
- `XAML` 里 `Converter`、`Style` 必须用 `StaticResource`；只有画刷/颜色/字体等可冻结资源才用 `DynamicResource`。主题切换依赖 `ThemeService.Apply` 直接替换 `*Brush` 资源（`SolidColorBrush.Color` 上的 DynamicResource 在 Freezable 上不生效）。

## 主题

- 主题色 12 套（四字命名，热力色带随主题与深浅色切换）在 `Services/ThemeService.cs` 的 `Palettes`，**第一项就是默认主题（当前为薄荷汽水 MintSoda）**。`ThemeService.CurrentTheme` 的初值、`ThemeService.Apply` 的兜底值、`Models/AppSettings.Appearance.Theme` 的默认值三处要保持一致。
- 自绘控件（键盘、鼠标、手柄）通过 `ThemeService.Changed` 重绘；文字颜色用 `ThemeService.HeatText(bg)` 自动取黑/白。
- 「显示千分位分隔符」「小按键用 K / M 缩写」两个开关已在 1.1.1 移除：`NumberFormatService` 只剩 `Format(int/long)`，一律输出带千分位的完整数字。

## 图标与标志

- `Assets/logo.png`：程序内标志与 README 头图，1254×1254。**保留原图的纯黑底**——抠成透明会让键盘缝、手柄轮廓这些深色细节一起消失，浅色模式下反而看不清；**四角是超椭圆圆角（拉梅曲线，n=5）**，由 `D:\DSH\temp\Squircle.cs` 这类脚本对原方形图做 alpha 遮罩生成（4×4 超采样抗锯齿），所以角上是真透明，不再需要 `CornerClip`。
- `Assets/app-icon.ico`：窗口 / 任务栏 / 托盘图标，由同一张 logo 生成 16、24、32、48、64、128、256 七个尺寸，每帧用 PNG 压缩。
- 换图标时两个文件一起换，PNG 保持正方形，ICO 必须带 256 尺寸，否则大图标视图会糊。「拉梅曲线」不是普通的圆角矩形：`|x/a|^n + |y/b|^n ≤ 1`，n 取 4–6 之间过渡最像成熟系统的图标（n=2 是正圆，n→∞ 是直角）。

## 按键趋势（1.1.3）

- 页面：`Views/KeyTrendView.xaml(.cs)`（左栏已选列表 + 右侧折线），折线是自绘的 `Views/TrendChartView.xaml.cs`（`Series` / `Labels` / `IsHourly` / `EmptyText` 四个依赖属性）。
- 数据：`Services/InputHistoryService.cs` 把键盘 / 鼠标 / 手柄三个库统一成 `KeyRef(InputSource, Id, Label)`，`Query()` 合并明细、小时表、天表后返回「token → 桶起点 → 次数」。
- **同名键隔离**：键盘和手柄都有 A / B，选中集合一律用 `KeyRef.Token`（`来源:键名`，如 `0:A` / `2:A`）。三个自绘控件都有 `SelectionPrefix` 依赖属性，比对时拼成 `<前缀>:<键 id>`；`KeyTrendViewModel.PickerSelectedIds` 必须给 `Token`，给裸 `Id` 会让面板里所有选中键都不亮。
- 配色：`Views/TrendPalette.cs` 固定色相表（第一条永远是主题色），不要改成「主题色 + 固定偏移」，薄荷汽水下那样会得到两条几乎一样的青色。
- 时间桶：今天 / 昨天按小时 24 档（未来的小时用 `null` 表示「还没到」，折线断开），近七天 / 近三十天按天；自定义范围单日按小时、跨天按天。
- 纵轴：`TrendChartView.NiceAxis(peak)` 先留 5% 余量，再按 1 / 2 / 5 / 2.5 / 1.5 / 3 … 的「漂亮比例」挑步长，约束刻度落在 3–5 段；`mantissa × 10^exp` 落不到整数的比例（1.25、12.5）必须跳过。
- 三张热力图控件（`PickerMode="True"` 时）加了点击与悬停：事件挂在画布上、靠 `Tag` 找键，点数字/描边也算命中；键面上那层「柔光」`Path` 必须 `IsHitTestVisible = false`，否则会挡住点击。

## 手柄热力图样式（备用方案记录）

- 手柄热力图有**两套画法**，都在 `Views/GamepadShapeView.xaml.cs` 里，由 `Services/GamepadLayoutService.cs` 的 `Current` 决定：
  - `Tile` —— 键帽式：无机身轮廓，按键排成大键帽分区（左右两列肩键、左摇杆 + 十字、中间 Back/Start、右侧 ABXY 菱形 + 右摇杆）。**1.1.1 起固定使用这一套**，设置页已删掉切换开关。
  - `Form` —— 手柄形：保留 `BodyData` 手柄轮廓（斜向渐变 + 两侧握把暗部 + 上沿柔光），按键按真实手柄位置摆放。代码完整保留（`FormLayout()`、机身绘制、rim 路径），只是没有入口。
- 要恢复手柄形：把 `GamepadLayoutService.Current` 的初值改成 `Form`（或调用 `GamepadLayoutService.Set(GamepadLayoutService.Form)`），设置页无需改动即可显示；两种样式的按键集合与数字排版逻辑共用，加新按键只需在 `FormLayout()` / `TileLayout()` 里各加一行 `PadKey`。
- `AppSettings.Appearance.GamepadLayout` 字段保留给以后恢复用，当前启动不再读取它。

## 发布前自检

- 首页、热力图、鼠标/键盘/手柄记录页、按键趋势、应用日志、设置、关于都能打开；
- 深色模式下没有白底残留、文字可读；
- 切换主题色后，键盘图例、首页胶囊、键帽颜色都跟着变；
- 最大化窗口后键盘热图放大；
- 按键趋势页选两三个键，折线颜色互不相同，左侧列表的底色与描边跟着线色走。

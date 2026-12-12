using System.IO.Pipes;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace PressViewer.Service;

public class UsageTrackingService : BackgroundService
{
    private readonly ILogger<UsageTrackingService> _logger;
    private long _todaySeconds;
    private DateTime _todayDate;
    private bool _isRunning;

    /// <summary>上一段落盘时的墙钟时刻，用它算这一段的真实跨度。</summary>
    private DateTime _lastTickUtc = DateTime.UtcNow;

    private readonly object _lock = new(); // 线程同步锁
    private const string DbFile = "pc_usage.db";
    private const string LegacyDbPath = @"C:\ProgramData\XAssistant\UsageTracker\pc_usage.db";
    private static readonly string DbFolder = Path.Combine(AppContext.BaseDirectory, "data");
    private static readonly string DbPath = Path.Combine(DbFolder, DbFile);

    /* 数据跟着服务目录走；首次启动把 ProgramData 里的旧库复制过来。 */
    static UsageTrackingService()
    {
        try
        {
            Directory.CreateDirectory(DbFolder);
            if (!File.Exists(DbPath) && File.Exists(LegacyDbPath))
                File.Copy(LegacyDbPath, DbPath);
        }
        catch
        {
            // 迁移失败不阻塞服务启动
        }
    }
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(7); // 定时保存间隔

    /// <summary>无键盘/鼠标输入超过这个秒数就认为人不在电脑前，暂停计时。</summary>
    private const long IdleThresholdSeconds = 600;

    /// <summary>
    /// 单次落盘允许的最大墙钟跨度。定时保存是 7 秒一次，超过这个值说明进程被冻结过
    /// （休眠 / 待机 / 被反作弊暂停 / 系统时间被改），这段空档不能算成使用时长。
    /// 2026-11-28 实测：合盖三天后再开机，Stopwatch 把 66 小时全记了进去。
    /// </summary>
    private const int MaxTickDriftSeconds = 30;

    /// <summary>一天最多 24 小时，超过一定是异常累计，直接截断。</summary>
    private const long MaxDailySeconds = 86400;

    private volatile bool _isIdle;

    public UsageTrackingService(ILogger<UsageTrackingService> logger)
    {
        _logger = logger;
        _todayDate = DateTime.Today;
        _todaySeconds = LoadTodaySeconds();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // 服务在 Session 0，SystemEvents 收不到用户会话的电源广播，这里再走一遍系统级回调。
        PowerMonitor.Suspended += OnSystemSuspended;
        PowerMonitor.Resumed += OnSystemResumed;
        PowerMonitor.DisplayStateChanged += OnDisplayStateChanged;
        if (!PowerMonitor.Initialize())
        {
            _logger.LogWarning("电源 / 显示器通知注册失败，睡眠与合盖只能靠时间跳变兜底。");
        }
        else
        {
            _logger.LogInformation("电源与显示器通知已注册。");
        }

        StartSession();
    }

    private void InitializeDatabase()
    {
        Directory.CreateDirectory(DbFolder);
        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();

        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS DailyUsage (
                Date TEXT PRIMARY KEY,
                Seconds INTEGER NOT NULL
            )
            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SessionEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                EventType TEXT NOT NULL,
                Timestamp TEXT NOT NULL,
                Date TEXT NOT NULL,
                TotalSeconds INTEGER NOT NULL
            )
            """;
        cmd.ExecuteNonQuery();

        // 心跳：每次落盘时顺手记「最后一次确认还活着」的时刻与累计秒数。
        // 断电 / 强杀时进程走不到 Dispose，下次启动只能靠它补一条 ServiceStopped。
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ServiceHeartbeat (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                Timestamp TEXT NOT NULL,
                Date TEXT NOT NULL,
                TotalSeconds INTEGER NOT NULL
            )
            """;
        cmd.ExecuteNonQuery();
    }

    // 线程安全的“获取今日总秒数”
    public long GetTodaySeconds()
    {
        lock (_lock)
        {
            if (!_isRunning)
                return _todaySeconds;

            // 用墙钟差而不是秒表：秒表在系统休眠期间照走，墙钟差可以做异常判断
            var drift = (DateTime.UtcNow - _lastTickUtc).TotalSeconds;
            if (drift <= 0 || drift > MaxTickDriftSeconds)
                return _todaySeconds;

            return _todaySeconds + (long)drift;
        }
    }

    private void StartSession()
    {
        lock (_lock)
        {
            if (!_isRunning)
            {
                _lastTickUtc = DateTime.UtcNow;
                _isRunning = true;
                _logger.LogInformation("Session started.");
            }
        }
    }

    private void StopSessionAndSave()
    {
        lock (_lock)
        {
            if (!_isRunning)
                return;

            var now = DateTime.UtcNow;
            var drift = (now - _lastTickUtc).TotalSeconds;
            _lastTickUtc = now;
            _isRunning = false;

            // 休眠 / 冻结后恢复时墙钟差会远大于保存周期，这段人不在电脑前，丢掉
            if (drift <= 0 || drift > MaxTickDriftSeconds)
            {
                if (drift > MaxTickDriftSeconds)
                {
                    _logger.LogWarning(
                        "跳过一段 {Minutes:F0} 分钟的时间跳变（休眠或进程被冻结），不计入使用时长",
                        drift / 60
                    );
                }

                return;
            }

            AccumulateSeconds(drift);
        }
    }

    /// <summary>把一段时长累加到当天；跨天先切到新日期，单日封顶 24 小时。</summary>
    private void AccumulateSeconds(double seconds)
    {
        var today = DateTime.Today;
        if (_todayDate != today)
        {
            _todayDate = today;
            _todaySeconds = LoadTodaySeconds();
        }

        var add = (long)Math.Round(seconds);
        if (add <= 0)
            return;

        var target = _todaySeconds + add;
        if (target > MaxDailySeconds)
        {
            _logger.LogWarning("当日累计超过 24 小时（{Seconds}s），已截断到上限", target);
            target = MaxDailySeconds;
        }

        _todaySeconds = target;
        SaveTodaySeconds(_todaySeconds);
    }

    private volatile bool _isSuspended;

    /// <summary>显示器灭（合盖 / 息屏 / 锁屏）期间不计时。</summary>
    private volatile bool _displayOff;

    /// <summary>电源与显示器事件只在回调里入队，真正的停表/写库放在主循环，避免卡住系统电源线程。</summary>
    private enum PowerSignal
    {
        Suspend,
        Resume,
        DisplayOff,
        DisplayOn,
    }

    private readonly Queue<PowerSignal> _powerSignals = new();
    private readonly object _powerLock = new();

    /// <summary>主程序每次查询今日时长时顺带上报「距离最后一次输入的秒数」。</summary>
    private long _clientIdleSeconds = -1;

    private DateTime _clientIdleAt = DateTime.MinValue;

    /// <summary>上报值的有效期：主程序没在跑或已经退出时，回落到系统接口。</summary>
    private const int ClientIdleTtlSeconds = 60;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            QueuePowerSignal(PowerSignal.Suspend);
        else if (e.Mode == PowerModes.Resume)
            QueuePowerSignal(PowerSignal.Resume);
    }

    private void OnSystemSuspended() => QueuePowerSignal(PowerSignal.Suspend);

    private void OnSystemResumed() => QueuePowerSignal(PowerSignal.Resume);

    private void OnDisplayStateChanged(bool displayOn) =>
        QueuePowerSignal(displayOn ? PowerSignal.DisplayOn : PowerSignal.DisplayOff);

    private void QueuePowerSignal(PowerSignal signal)
    {
        lock (_powerLock)
        {
            _powerSignals.Enqueue(signal);
        }
    }

    /// <summary>处理挂起 / 恢复 / 显示器开关：睡觉、合盖、息屏都不该算使用时长。</summary>
    private void DrainPowerSignals()
    {
        while (true)
        {
            PowerSignal signal;
            lock (_powerLock)
            {
                if (_powerSignals.Count == 0)
                    return;
                signal = _powerSignals.Dequeue();
            }

            switch (signal)
            {
                case PowerSignal.Suspend:
                    if (_isSuspended)
                        break;
                    _isSuspended = true;
                    StopSessionAndSave();
                    LogEvent("Suspend");
                    _logger.LogInformation("系统挂起，停止计时。");
                    break;

                case PowerSignal.Resume:
                    if (!_isSuspended)
                        break;
                    _isSuspended = false;
                    CheckDayRollover();
                    LogEvent("Resume");
                    // 醒来先当作人回来了，下一次输入检测再纠正
                    _isIdle = false;
                    TryStartSession();
                    WriteHeartbeat(GetTodaySeconds());
                    _logger.LogInformation("系统恢复，继续计时。");
                    break;

                case PowerSignal.DisplayOff:
                    if (_displayOff)
                        break;
                    _displayOff = true;
                    StopSessionAndSave();
                    _logger.LogInformation("显示器关闭（合盖或息屏），停止计时。");
                    break;

                case PowerSignal.DisplayOn:
                    if (!_displayOff)
                        break;
                    _displayOff = false;
                    _isIdle = false;
                    TryStartSession();
                    _logger.LogInformation("显示器亮起，继续计时。");
                    break;
            }
        }
    }

    /// <summary>只有在系统醒着、屏幕亮着、人也没走的时候才开表。</summary>
    private void TryStartSession()
    {
        if (!_isSuspended && !_displayOff && !_isIdle)
            StartSession();
    }

    private void CheckDayRollover()
    {
        lock (_lock)
        {
            var today = DateTime.Today;
            if (_todayDate != today)
            {
                _todayDate = today;
                _todaySeconds = LoadTodaySeconds(); // 新一天的初始值
                _logger.LogInformation("Day rolled over, loaded: {Seconds}s", _todaySeconds);
            }        }
    }

    private void SaveTodaySeconds(long seconds)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DailyUsage(Date, Seconds) VALUES ($date, $seconds)
            ON CONFLICT(Date) DO UPDATE SET Seconds = $seconds
            """;
        cmd.Parameters.AddWithValue("$date", _todayDate.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$seconds", seconds);
        cmd.ExecuteNonQuery();

        try
        {
            WriteHeartbeat(conn, seconds, DateTime.Now, _todayDate);
        }
        catch (Exception ex)
        {
            // 心跳只是补边界用的辅助数据，写不进去不能影响 DailyUsage
            _logger.LogWarning(ex, "写入心跳失败");
        }
    }

    private void WriteHeartbeat(long seconds)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={DbPath}");
            conn.Open();
            WriteHeartbeat(conn, seconds, DateTime.Now, _todayDate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入心跳失败");
        }
    }

    private static void WriteHeartbeat(
        SqliteConnection conn,
        long seconds,
        DateTime timestamp,
        DateTime date
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ServiceHeartbeat (Id, Timestamp, Date, TotalSeconds)
            VALUES (1, $timestamp, $date, $seconds)
            ON CONFLICT(Id) DO UPDATE SET
                Timestamp = $timestamp,
                Date = $date,
                TotalSeconds = $seconds
            """;
        cmd.Parameters.AddWithValue("$timestamp", timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        cmd.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$seconds", seconds);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 上次进程没有走到 Dispose（断电 / 强杀 / 被杀）时，最后一条 SessionEvents 会停在
    /// ServiceStarted 或 Resume。用最后一次心跳补一条 ServiceStopped 把区间闭合；
    /// 补的时间是「最后一次确认还活着」，不会把停机空档算进去。
    /// </summary>
    private void BackfillStopEventIfNeeded()
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={DbPath}");
            conn.Open();

            string? lastType;
            string? lastTimestamp;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT EventType, Timestamp FROM SessionEvents ORDER BY Id DESC LIMIT 1";
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return;
                lastType = reader.GetString(0);
                lastTimestamp = reader.GetString(1);
            }

            // Suspend / ServiceStopped 本身就是闭合事件，不需要补
            if (
                lastType is null
                || lastTimestamp is null
                || lastType is "Suspend" or "ServiceStopped"
            )
                return;

            string? heartbeatTimestamp;
            string? heartbeatDate;
            long heartbeatSeconds;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT Timestamp, Date, TotalSeconds FROM ServiceHeartbeat WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return;
                heartbeatTimestamp = reader.GetString(0);
                heartbeatDate = reader.GetString(1);
                heartbeatSeconds = reader.GetInt64(2);
            }

            // 心跳必须晚于最后一条「开始」事件；更早的心跳属于上一轮，不能拿来补
            if (string.CompareOrdinal(heartbeatTimestamp, lastTimestamp) <= 0)
                return;

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO SessionEvents (EventType, Timestamp, Date, TotalSeconds)
                    VALUES ('ServiceStopped', $timestamp, $date, $seconds)
                    """;
                cmd.Parameters.AddWithValue("$timestamp", heartbeatTimestamp);
                cmd.Parameters.AddWithValue("$date", heartbeatDate);
                cmd.Parameters.AddWithValue("$seconds", heartbeatSeconds);
                cmd.ExecuteNonQuery();
            }

            _logger.LogWarning(
                "上次未正常收尾（最后事件 {LastType} @ {LastTimestamp}），已在心跳 {Heartbeat} 补写 ServiceStopped",
                lastType,
                lastTimestamp,
                heartbeatTimestamp
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "补写上次未收尾的 ServiceStopped 失败");
        }
    }

    private long LoadTodaySeconds()
    {
        if (!File.Exists(DbPath))
            return 0;
        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Seconds FROM DailyUsage WHERE Date = $date";
        cmd.Parameters.AddWithValue("$date", DateTime.Today.ToString("yyyy-MM-dd"));
        var result = cmd.ExecuteScalar();
        var seconds = result is long sec ? sec : 0;
        // 旧版本可能写进过超过一天的脏值，读进来先压回合法范围
        return Math.Clamp(seconds, 0, MaxDailySeconds);
    }

    /// <summary>
    /// 向 SessionEvents 表插入一条事件记录
    /// </summary>
    /// <param name="eventType">事件类型，如 Start、Suspend、Resume、Stop</param>
    private void LogEvent(string eventType)
    {
        try
        {
            var now = DateTime.Now;
            var totalSeconds = GetTodaySeconds(); // 线程安全调用

            using var conn = new SqliteConnection($"Data Source={DbPath}");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SessionEvents (EventType, Timestamp, Date, TotalSeconds)
                VALUES ($type, $timestamp, $date, $seconds)
                """;
            cmd.Parameters.AddWithValue("$type", eventType);
            cmd.Parameters.AddWithValue("$timestamp", now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            cmd.Parameters.AddWithValue("$date", now.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$seconds", totalSeconds);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            // 记录事件失败不应影响主流程
            _logger.LogWarning(ex, "Failed to log event {EventType}", eventType);
        }
    }

    // ---- 后台主循环：专门处理命名管道请求 ----
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 确保数据库及表结构存在
        InitializeDatabase();

        // 先补上次没收尾的边界，再写本次的 ServiceStarted（顺序不能反）
        BackfillStopEventIfNeeded();

        // 如果需要，处理跨天
        CheckDayRollover();
        if (!_isRunning)
        {
            StartSession();
        }

        LogEvent("ServiceStarted");
        WriteHeartbeat(GetTodaySeconds());

        _logger.LogInformation(
            "Service started. Listening on named pipe with periodic save every {Interval}s.",
            SaveInterval.TotalSeconds
        );

        while (!stoppingToken.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(
                "UsageTrackerPipe",
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous
            );

            // 绑定一个可取消的 token，用于定时中断等待
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            var connectionTask = server.WaitForConnectionAsync(cts.Token);
            var delayTask = Task.Delay(SaveInterval, stoppingToken);

            // 谁先完成
            var completed = await Task.WhenAny(connectionTask, delayTask);

            if (completed == connectionTask)
            {
                // 管道连接成功：主程序会先发一行 idle=<秒>，旧版客户端不发，
                // 所以读取带超时，读不到就当没上报，绝不阻塞回复。
                var reportedIdle = await ReadClientIdleAsync(server, stoppingToken);
                if (reportedIdle >= 0)
                {
                    _clientIdleSeconds = reportedIdle;
                    _clientIdleAt = DateTime.UtcNow;
                }

                try
                {
                    var seconds = GetTodaySeconds();
                    var data = Encoding.UTF8.GetBytes(seconds.ToString());
                    await server.WriteAsync(data, 0, data.Length, stoppingToken);
                    await server.FlushAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to respond to pipe client");
                }

                // 客户端轮询同样要把秒表里的时长落库，否则只要 UI 在轮询，
                // 7 秒定时保存就永远不会触发（2026-10-10 实测库里的当日值一直滞后）。
                SaveSessionAndRestart();
            }
            else
            {
                // 定时保存触发，取消未完成的连接等待
                cts.Cancel();
                try
                {
                    await connectionTask; // 如果没抛异常，说明连接成功！
                    // 补救：发送当前数据
                    var seconds = GetTodaySeconds();
                    var data = Encoding.UTF8.GetBytes(seconds.ToString());
                    await server.WriteAsync(data, 0, data.Length, stoppingToken);
                    await server.FlushAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    // 连接确实被取消了，无需处理
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "补救回复失败");
                }

                // 正常执行定时保存
                SaveSessionAndRestart();
            }

            server.Dispose();
        }
    }

    /// <summary>
    /// 读客户端发来的一行 `idle=&lt;秒&gt;`。返回 -1 表示没发、格式不对或超时（旧版客户端）。
    /// </summary>
    private static async Task<long> ReadClientIdleAsync(
        NamedPipeServerStream server,
        CancellationToken stoppingToken
    )
    {
        try
        {
            var buffer = new byte[64];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
            var read = await server.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
            if (read <= 0)
                return -1;

            var text = Encoding.UTF8.GetString(buffer, 0, read).Trim();
            const string prefix = "idle=";
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                return -1;

            return long.TryParse(text.AsSpan(prefix.Length), out var idle) && idle >= 0
                ? idle
                : -1;
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
    }

    /// <summary>把秒表里的时长落库，处理跨天，再按挂起 / 息屏 / 空闲状态决定是否重新计时。</summary>
    private void SaveSessionAndRestart()
    {
        DrainPowerSignals();
        StopSessionAndSave();
        CheckDayRollover();
        UpdateIdleState();
        TryStartSession();
    }

    /// <summary>
    /// 按「最后一次输入」的间隔判断用户是否离开。离开超过阈值就停表并补一条 Suspend，
    /// 有人动键鼠后补 Resume 继续计时——否则通宵开着机整夜都会被算成使用时长。
    /// 服务自己拿不到交互会话的输入时间（WTSINFOW.LastInputTime 在这台机器上恒为 0），
    /// 所以优先用主程序随查询上报的秒数。
    /// </summary>
    private void UpdateIdleState()
    {
        var idleSeconds = ReportedIdleSeconds();
        if (idleSeconds < 0)
            idleSeconds = UserIdleDetector.IdleSeconds();
        if (idleSeconds < 0)
            return; // 拿不到输入时间就沿用上一次的判断，不擅自停表

        var nowIdle = idleSeconds >= IdleThresholdSeconds;
        if (nowIdle == _isIdle)
            return;

        _isIdle = nowIdle;
        if (nowIdle)
        {
            StopSessionAndSave();
            LogEvent("Suspend");
            _logger.LogInformation("无输入 {Seconds} 秒，暂停计时。", idleSeconds);
        }
        else
        {
            LogEvent("Resume");
            TryStartSession();
            WriteHeartbeat(GetTodaySeconds());
            _logger.LogInformation("检测到新的输入，恢复计时。");
        }
    }

    /// <summary>主程序上报的空闲秒数；过期或没上报过时返回 -1。</summary>
    private long ReportedIdleSeconds()
    {
        var reportedAt = _clientIdleAt;
        if (reportedAt == DateTime.MinValue)
            return -1;
        if ((DateTime.UtcNow - reportedAt).TotalSeconds > ClientIdleTtlSeconds)
            return -1;
        return _clientIdleSeconds;
    }

    public override void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        PowerMonitor.Suspended -= OnSystemSuspended;
        PowerMonitor.Resumed -= OnSystemResumed;
        PowerMonitor.DisplayStateChanged -= OnDisplayStateChanged;
        PowerMonitor.Shutdown();
        StopSessionAndSave();
        LogEvent("ServiceStopped");
        base.Dispose();
    }
}

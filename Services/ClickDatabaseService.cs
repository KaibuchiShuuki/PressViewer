using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading;
using Timer = System.Threading.Timer;
using Microsoft.Data.Sqlite;
using PressViewer.Models;
using PressViewer.Services.Interfaces;

namespace PressViewer.Services;

/// <summary>
/// 点击明细存储。写入走「入队 + 后台批量提交」：钩子回调只做一次 TryWrite，
/// 不再在 UI 线程里开连接、写盘，避免低级鼠标钩子阻塞系统输入。
/// </summary>
public class ClickDatabaseService : IClickDatabaseService, IDisposable
{
    private static readonly string ConnectionString = InitializeConnectionString();

    private readonly ConcurrentQueue<MouseClickRecord> _pending = new();
    private readonly object _writeLock = new();
    private SqliteConnection? _writeConnection;
    private Timer? _flushTimer;
    private volatile bool _disposed;

    private static string InitializeConnectionString()
    {
        // 获取 AppData 目录，不存在则创建
        string appDataFolder = AppDataPathHelper.GetAppDataFolder();
        Directory.CreateDirectory(appDataFolder);

        string dbPath = Path.Combine(appDataFolder, "click_data.db");
        return $"Data Source={dbPath}";
    }

    public ClickDatabaseService()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        var command = connection.CreateCommand();
        // ClickDaily / CompactedDays 供「压缩历史数据」使用：老记录按天汇总后明细删除。
        command.CommandText =
            @"
            CREATE TABLE IF NOT EXISTS ClickRecords (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Button TEXT NOT NULL,
                ClickTime TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ClickDaily (
                Button TEXT NOT NULL,
                Day TEXT NOT NULL,
                Count INTEGER NOT NULL,
                PRIMARY KEY (Button, Day)
            );
            CREATE TABLE IF NOT EXISTS ClickHourly (
                Button TEXT NOT NULL,
                Day TEXT NOT NULL,
                Hour INTEGER NOT NULL,
                Count INTEGER NOT NULL,
                PRIMARY KEY (Button, Day, Hour)
            );
            CREATE TABLE IF NOT EXISTS CompactedDays (
                Day TEXT PRIMARY KEY,
                CompactedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_ClickRecords_Time ON ClickRecords(ClickTime);
        ";
        command.ExecuteNonQuery();

        _flushTimer = new Timer(_ => FlushPending(), null, 500, 500);
    }

    /// <summary>钩子线程调用：只入队，不碰磁盘。</summary>
    public void EnqueueClick(MouseClickRecord record)
    {
        if (_disposed)
            return;
        _pending.Enqueue(record);
    }

    public void SaveClick(MouseClickRecord record)
    {
        EnqueueClick(record);
    }

    /// <summary>把队列里的记录一批写完（常驻连接 + 单事务 + WAL）。</summary>
    private void FlushPending()
    {
        if (_pending.IsEmpty)
            return;

        var batch = new List<MouseClickRecord>(128);
        while (batch.Count < 2048 && _pending.TryDequeue(out var record))
            batch.Add(record);

        if (batch.Count == 0)
            return;

        lock (_writeLock)
        {
            try
            {
                var connection = EnsureWriteConnection();
                using var tx = connection.BeginTransaction();
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO ClickRecords (Button, ClickTime) VALUES (@b, @t)";
                var buttonParam = cmd.Parameters.Add("@b", SqliteType.Text);
                var timeParam = cmd.Parameters.Add("@t", SqliteType.Text);

                foreach (var record in batch)
                {
                    buttonParam.Value = record.Button;
                    timeParam.Value = record.ClickTime.ToString("o");
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                _writeConnection?.Dispose();
                _writeConnection = null;
            }
        }
    }

    private SqliteConnection EnsureWriteConnection()
    {
        if (_writeConnection == null)
        {
            _writeConnection = new SqliteConnection(ConnectionString);
            _writeConnection.Open();
            using var pragma = _writeConnection.CreateCommand();
            pragma.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=3000;";
            pragma.ExecuteNonQuery();
        }
        else if (_writeConnection.State != ConnectionState.Open)
        {
            _writeConnection.Open();
        }

        return _writeConnection;
    }

    /// <summary>某一天的按键次数（明细 + 按天汇总）。</summary>
    public Dictionary<string, int> GetClickCountsByDate(DateTime date)
    {
        return GetClickCounts(date.Date, date.Date.AddDays(1));
    }

    public Dictionary<string, int> GetClickCounts(DateTime from, DateTime toExclusive)
    {
        FlushPending();
        var counts = NewCounts();

        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                @"
        SELECT Button, COUNT(*)
        FROM ClickRecords
        WHERE ClickTime >= @from AND ClickTime < @to
        GROUP BY Button";
            cmd.Parameters.AddWithValue("@from", from.ToString("o"));
            cmd.Parameters.AddWithValue("@to", toExclusive.ToString("o"));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        string fromDay = from.ToString("yyyy-MM-dd");
        string toDay = toExclusive.ToString("yyyy-MM-dd");
        MergeDaily(connection, counts, fromDay, toDay);
        MergeHourly(connection, counts, fromDay, toDay);
        return counts;
    }

    // 后续分析用：获取所有记录或聚合数据（压缩过的历史不再有明细）
    public List<MouseClickRecord> GetAllRecords()
    {
        var records = new List<MouseClickRecord>();
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Button, ClickTime FROM ClickRecords ORDER BY ClickTime";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            records.Add(
                new MouseClickRecord
                {
                    Id = reader.GetInt64(0),
                    Button = reader.GetString(1),
                    ClickTime = DateTime.Parse(reader.GetString(2)),
                }
            );
        }
        return records;
    }

    public Dictionary<string, int> GetClickCounts()
    {
        FlushPending();
        var counts = NewCounts();
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT Button, COUNT(*) FROM ClickRecords GROUP BY Button";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        MergeDaily(connection, counts, null, null);
        MergeHourly(connection, counts, null, null);
        return counts;
    }

    private static Dictionary<string, int> NewCounts() =>
        new()
        {
            { "Left", 0 },
            { "Middle", 0 },
            { "Right", 0 },
        };

    /// <summary>把按天汇总的那部分加进结果；fromDay / toDay 为空表示全部时间。</summary>
    private static void MergeDaily(
        SqliteConnection connection,
        Dictionary<string, int> counts,
        string? fromDay,
        string? toDay
    )
    {
        using var cmd = connection.CreateCommand();
        if (fromDay is not null && toDay is not null)
        {
            cmd.CommandText =
                @"
        SELECT Button, SUM(Count)
        FROM ClickDaily
        WHERE Day >= @fromDay AND Day < @toDay
        GROUP BY Button";
            cmd.Parameters.AddWithValue("@fromDay", fromDay);
            cmd.Parameters.AddWithValue("@toDay", toDay);
        }
        else
        {
            cmd.CommandText = "SELECT Button, SUM(Count) FROM ClickDaily GROUP BY Button";
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string button = reader.GetString(0);
            int value = (int)reader.GetInt64(1);
            counts[button] = counts.TryGetValue(button, out int old) ? old + value : value;
        }
    }

    /// <summary>把按小时汇总的那部分加进结果；fromDay / toDay 为空表示全部时间。</summary>
    private static void MergeHourly(
        SqliteConnection connection,
        Dictionary<string, int> counts,
        string? fromDay,
        string? toDay
    )
    {
        using var cmd = connection.CreateCommand();
        if (fromDay is not null && toDay is not null)
        {
            cmd.CommandText =
                @"
        SELECT Button, SUM(Count)
        FROM ClickHourly
        WHERE Day >= @fromDay AND Day < @toDay
        GROUP BY Button";
            cmd.Parameters.AddWithValue("@fromDay", fromDay);
            cmd.Parameters.AddWithValue("@toDay", toDay);
        }
        else
        {
            cmd.CommandText = "SELECT Button, SUM(Count) FROM ClickHourly GROUP BY Button";
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string button = reader.GetString(0);
            int value = (int)reader.GetInt64(1);
            counts[button] = counts.TryGetValue(button, out int old) ? old + value : value;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _flushTimer?.Dispose();
        _flushTimer = null;
        FlushPending();
        lock (_writeLock)
        {
            _writeConnection?.Dispose();
            _writeConnection = null;
        }
    }
}

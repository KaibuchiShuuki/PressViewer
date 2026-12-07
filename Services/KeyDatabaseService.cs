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
/// 按键明细存储。写入走「入队 + 后台批量提交」：钩子回调只做一次 TryWrite，
/// 不再在 UI 线程里开连接、写盘，避免低级键盘钩子阻塞系统输入。
/// </summary>
public class KeyDatabaseService : IKeyDatabaseService, IDisposable
{
    private static readonly string ConnectionString = InitializeConnectionString();

    private static string InitializeConnectionString()
    {
        string folder = AppDataPathHelper.GetAppDataFolder();
        Directory.CreateDirectory(folder);
        string dbPath = Path.Combine(folder, "key_data.db");
        return $"Data Source={dbPath}";
    }

    private readonly ConcurrentQueue<KeyPressRecord> _pending = new();
    private readonly object _writeLock = new();
    private SqliteConnection? _writeConnection;
    private Timer? _flushTimer;
    private volatile bool _disposed;

    public KeyDatabaseService()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        var cmd = connection.CreateCommand();
        // KeyPressDaily / CompactedDays 供「压缩历史数据」使用：老记录按天汇总后明细删除。
        cmd.CommandText =
            @"
            CREATE TABLE IF NOT EXISTS KeyPressRecords (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Key TEXT NOT NULL,
                PressTime TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS KeyPressDaily (
                Key TEXT NOT NULL,
                Day TEXT NOT NULL,
                Count INTEGER NOT NULL,
                PRIMARY KEY (Key, Day)
            );
            CREATE TABLE IF NOT EXISTS KeyPressHourly (
                Key TEXT NOT NULL,
                Day TEXT NOT NULL,
                Hour INTEGER NOT NULL,
                Count INTEGER NOT NULL,
                PRIMARY KEY (Key, Day, Hour)
            );
            CREATE TABLE IF NOT EXISTS CompactedDays (
                Day TEXT PRIMARY KEY,
                CompactedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_KeyPressRecords_Time ON KeyPressRecords(PressTime);";
        cmd.ExecuteNonQuery();

        _flushTimer = new Timer(_ => FlushPending(), null, 500, 500);
    }

    /// <summary>钩子线程调用：只入队，不碰磁盘。</summary>
    public void EnqueueKeyPress(KeyPressRecord record)
    {
        if (_disposed)
            return;
        _pending.Enqueue(record);
    }

    public void SaveKeyPress(KeyPressRecord record)
    {
        EnqueueKeyPress(record);
    }

    /// <summary>把队列里的记录一批写完（常驻连接 + 单事务 + WAL）。</summary>
    private void FlushPending()
    {
        if (_pending.IsEmpty)
            return;

        var batch = new List<KeyPressRecord>(256);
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
                cmd.CommandText = "INSERT INTO KeyPressRecords (Key, PressTime) VALUES (@k, @t)";
                var keyParam = cmd.Parameters.Add("@k", SqliteType.Text);
                var timeParam = cmd.Parameters.Add("@t", SqliteType.Text);

                foreach (var record in batch)
                {
                    keyParam.Value = record.Key;
                    timeParam.Value = record.PressTime.ToString("o");
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                // 写失败就把这批丢掉，下一次 tick 继续；账号/磁盘异常不该拖垮界面。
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

    public Dictionary<string, int> GetKeyCounts()
    {
        return GetKeyCounts(null, null);
    }

    /// <summary>按范围统计每个键的次数。范围为空表示全部时间。
    /// 明细（KeyPressRecords）、按小时汇总（KeyPressHourly）、按天汇总（KeyPressDaily）三边相加，
    /// 压缩过历史数据也能算对。</summary>
    public Dictionary<string, int> GetKeyCounts(DateTime? from, DateTime? to)
    {
        FlushPending();

        var counts = new Dictionary<string, int>();
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        var cmd = connection.CreateCommand();
        if (from.HasValue && to.HasValue)
        {
            cmd.CommandText =
                @"
                SELECT Key, COUNT(*)
                FROM KeyPressRecords
                WHERE PressTime >= @from AND PressTime < @to
                GROUP BY Key";
            cmd.Parameters.AddWithValue("@from", from.Value.ToString("o"));
            cmd.Parameters.AddWithValue("@to", to.Value.ToString("o"));
        }
        else
        {
            cmd.CommandText = "SELECT Key, COUNT(*) FROM KeyPressRecords GROUP BY Key";
        }

        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        var daily = connection.CreateCommand();
        if (from.HasValue && to.HasValue)
        {
            daily.CommandText =
                @"
                SELECT Key, SUM(Count)
                FROM KeyPressDaily
                WHERE Day >= @fromDay AND Day < @toDay
                GROUP BY Key";
            daily.Parameters.AddWithValue("@fromDay", from.Value.ToString("yyyy-MM-dd"));
            daily.Parameters.AddWithValue("@toDay", to.Value.ToString("yyyy-MM-dd"));
        }
        else
        {
            daily.CommandText = "SELECT Key, SUM(Count) FROM KeyPressDaily GROUP BY Key";
        }

        using (var reader = daily.ExecuteReader())
        {
            while (reader.Read())
            {
                string key = reader.GetString(0);
                int value = (int)reader.GetInt64(1);
                counts[key] = counts.TryGetValue(key, out int old) ? old + value : value;
            }
        }

        var hourly = connection.CreateCommand();
        if (from.HasValue && to.HasValue)
        {
            hourly.CommandText =
                @"
                SELECT Key, SUM(Count)
                FROM KeyPressHourly
                WHERE Day >= @fromDay AND Day < @toDay
                GROUP BY Key";
            hourly.Parameters.AddWithValue("@fromDay", from.Value.ToString("yyyy-MM-dd"));
            hourly.Parameters.AddWithValue("@toDay", to.Value.ToString("yyyy-MM-dd"));
        }
        else
        {
            hourly.CommandText = "SELECT Key, SUM(Count) FROM KeyPressHourly GROUP BY Key";
        }

        using (var reader = hourly.ExecuteReader())
        {
            while (reader.Read())
            {
                string key = reader.GetString(0);
                int value = (int)reader.GetInt64(1);
                counts[key] = counts.TryGetValue(key, out int old) ? old + value : value;
            }
        }

        return counts;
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

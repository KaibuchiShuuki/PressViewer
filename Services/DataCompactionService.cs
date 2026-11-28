using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace PressViewer.Services;

/// <summary>历史数据压缩结果。</summary>
public sealed record CompactionResult(
    int DaysCompacted,
    long RecordsRemoved,
    long BytesBefore,
    long BytesAfter,
    string Message
)
{
    public long BytesSaved => Math.Max(0, BytesBefore - BytesAfter);
    public bool HasChanges => DaysCompacted > 0;
}

/// <summary>压缩前的体积预估，给设置页显示用。</summary>
public sealed record CompactionEstimate(
    long CurrentBytes,
    long EstimatedBytes,
    long DetailRows,
    long BucketRows
)
{
    /// <summary>一行明细 / 一桶记录在 SQLite 里大概占的字节数，实测 45~52，取中值估算。</summary>
    public const long BytesPerRow = 50;

    public long SavedBytes => Math.Max(0, CurrentBytes - EstimatedBytes);

    public string Text =>
        DetailRows == 0
            ? $"当前 {FormatSize(CurrentBytes)}，没有可压缩的明细。"
            : $"当前 {FormatSize(CurrentBytes)}，压缩后约 {FormatSize(EstimatedBytes)}"
                + $"（{DetailRows:N0} 条明细 → {BucketRows:N0} 条小时记录）。";

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / 1024.0 / 1024:F2} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}

/// <summary>
/// 把「今天之前」的按键明细（每次按键一行）压缩成「某天某小时某键按了几次」。
/// 三个输入设备各有一个库，表结构一致，只是列名不同。
/// 压缩过的日期记进 CompactedDays，下次不再扫描。
/// 压缩后统计查询会同时读明细表和按小时汇总表（以及早期按天汇总的旧表），界面看到的数字不变。
/// </summary>
public static class DataCompactionService
{
    private sealed record Store(
        string FileName,
        string Table,
        string KeyColumn,
        string TimeColumn,
        string DailyTable,
        string HourlyTable,
        string DisplayName
    );

    private static readonly Store[] Stores =
    {
        new(
            "key_data.db",
            "KeyPressRecords",
            "Key",
            "PressTime",
            "KeyPressDaily",
            "KeyPressHourly",
            "键盘"
        ),
        new(
            "click_data.db",
            "ClickRecords",
            "Button",
            "ClickTime",
            "ClickDaily",
            "ClickHourly",
            "鼠标"
        ),
        new(
            "gamepad_data.db",
            "GamepadPressRecords",
            "Button",
            "PressTime",
            "GamepadPressDaily",
            "GamepadPressHourly",
            "手柄"
        ),
    };

    /// <summary>估算压缩前后的体积，不写任何数据。</summary>
    public static CompactionEstimate Estimate()
    {
        string folder = AppDataPathHelper.GetAppDataFolder();
        string today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        long current = 0;
        long detailRows = 0;
        long bucketRows = 0;

        foreach (var store in Stores)
        {
            string path = Path.Combine(folder, store.FileName);
            if (!File.Exists(path))
                continue;

            current += new FileInfo(path).Length;
            using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
            try
            {
                connection.Open();
            }
            catch
            {
                continue;
            }

            using (var detail = connection.CreateCommand())
            {
                detail.CommandText =
                    $@"SELECT COUNT(*) FROM {store.Table} WHERE substr({store.TimeColumn}, 1, 10) < @today";
                detail.Parameters.AddWithValue("@today", today);
                detailRows += Convert.ToInt64(detail.ExecuteScalar() ?? 0);
            }

            using (var bucket = connection.CreateCommand())
            {
                bucket.CommandText =
                    $@"
                    SELECT COUNT(*) FROM (
                        SELECT 1 FROM {store.Table}
                        WHERE substr({store.TimeColumn}, 1, 10) < @today
                        GROUP BY {store.KeyColumn}, substr({store.TimeColumn}, 1, 13)
                    )";
                bucket.Parameters.AddWithValue("@today", today);
                bucketRows += Convert.ToInt64(bucket.ExecuteScalar() ?? 0);
            }

            // 旧按天数据迁移到小时表后行数会变多（一天最多 16 行），也算进去
            using (var daily = connection.CreateCommand())
            {
                daily.CommandText = $"SELECT COUNT(*) FROM {store.DailyTable}";
                try
                {
                    long rows = Convert.ToInt64(daily.ExecuteScalar() ?? 0);
                    bucketRows += rows * HourlyBucket.WorkHourCount;
                    detailRows += 0;
                }
                catch (SqliteException)
                {
                    // 老库没有这张表
                }
            }
        }

        long estimated = current + (bucketRows - detailRows) * CompactionEstimate.BytesPerRow;
        if (estimated < 0)
            estimated = 0;

        return new CompactionEstimate(current, estimated, detailRows, bucketRows);
    }

    /// <summary>压缩今天之前的所有明细记录。report 用来回报进度。</summary>
    public static CompactionResult Compact(Action<string>? report = null)
    {
        string folder = AppDataPathHelper.GetAppDataFolder();
        Directory.CreateDirectory(folder);

        string today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        long totalRemoved = 0;
        var allDays = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();
        long bytesBefore = 0;
        long bytesAfter = 0;

        foreach (var store in Stores)
        {
            string path = Path.Combine(folder, store.FileName);
            if (!File.Exists(path))
                continue;

            bytesBefore += new FileInfo(path).Length;
            report?.Invoke($"正在压缩{store.DisplayName}数据…");

            var (days, removed) = CompactStore(path, store, today, report);
            foreach (string day in days)
                allDays.Add(day);
            totalRemoved += removed;
            if (days.Count > 0)
                parts.Add($"{store.DisplayName} {days.Count} 天");

            // 压缩会让文件出现空洞，VACUUM 把空间真正还给磁盘。
            if (days.Count > 0)
                TryVacuum(path);

            bytesAfter += new FileInfo(path).Length;
        }

        int dayCount = allDays.Count;
        string message =
            dayCount == 0
                ? "没有需要压缩的历史数据。"
                : $"已压缩 {dayCount} 天（{string.Join("、", parts)}），共合并 {totalRemoved:N0} 条明细。";

        return new CompactionResult(dayCount, totalRemoved, bytesBefore, bytesAfter, message);
    }

    private static (List<string> Days, long Removed) CompactStore(
        string path,
        Store store,
        string today,
        Action<string>? report
    )
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        // 早期版本按天汇总过一部分数据，这里先把它按工作时段摊到小时表，之后只认小时表
        MigrateDailyToHourly(connection, store, report);

        var days = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                $@"
                SELECT DISTINCT substr({store.TimeColumn}, 1, 10) AS Day
                FROM {store.Table}
                WHERE substr({store.TimeColumn}, 1, 10) < @today
                  AND substr({store.TimeColumn}, 1, 10) NOT IN (SELECT Day FROM CompactedDays)
                ORDER BY Day";
            cmd.Parameters.AddWithValue("@today", today);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string? day = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(day))
                    days.Add(day);
            }
        }

        if (days.Count == 0)
            return (days, 0);

        long removed = 0;
        string now = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);

        using var transaction = connection.BeginTransaction();
        foreach (string day in days)
        {
            report?.Invoke($"正在合并 {day} 的{store.DisplayName}记录…");

            using (var sum = connection.CreateCommand())
            {
                sum.Transaction = transaction;
                sum.CommandText =
                    $@"
                    INSERT INTO {store.HourlyTable} ({store.KeyColumn}, Day, Hour, Count)
                    SELECT {store.KeyColumn}, @day, CAST(substr({store.TimeColumn}, 12, 2) AS INTEGER), COUNT(*)
                    FROM {store.Table}
                    WHERE substr({store.TimeColumn}, 1, 10) = @day
                    GROUP BY {store.KeyColumn}, substr({store.TimeColumn}, 12, 2)
                    ON CONFLICT({store.KeyColumn}, Day, Hour) DO UPDATE SET Count = Count + excluded.Count";
                sum.Parameters.AddWithValue("@day", day);
                sum.ExecuteNonQuery();
            }

            using (var del = connection.CreateCommand())
            {
                del.Transaction = transaction;
                del.CommandText =
                    $@"DELETE FROM {store.Table} WHERE substr({store.TimeColumn}, 1, 10) = @day";
                del.Parameters.AddWithValue("@day", day);
                removed += del.ExecuteNonQuery();
            }

            using (var mark = connection.CreateCommand())
            {
                mark.Transaction = transaction;
                mark.CommandText =
                    "INSERT OR REPLACE INTO CompactedDays (Day, CompactedAt) VALUES (@day, @at)";
                mark.Parameters.AddWithValue("@day", day);
                mark.Parameters.AddWithValue("@at", now);
                mark.ExecuteNonQuery();
            }
        }
        transaction.Commit();

        return (days, removed);
    }

    /// <summary>
    /// 把早期按天汇总的数据迁移到按小时表。
    /// 每天每个键一行，摊平到 08:00–23:59；迁移完删掉旧行，之后只查小时表。
    /// </summary>
    private static void MigrateDailyToHourly(
        SqliteConnection connection,
        Store store,
        Action<string>? report
    )
    {
        var pending = new List<(string Key, string Day, int Count)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText =
                $@"SELECT {store.KeyColumn}, Day, Count FROM {store.DailyTable} WHERE Count > 0";
            try
            {
                using var reader = read.ExecuteReader();
                while (reader.Read())
                    pending.Add((reader.GetString(0), reader.GetString(1), (int)reader.GetInt64(2)));
            }
            catch (SqliteException)
            {
                // 老版本的库可能还没有这张表，跳过就好
                return;
            }
        }

        if (pending.Count == 0)
            return;

        report?.Invoke($"正在把{store.DisplayName}的按天旧数据摊到小时…");
        using var transaction = connection.BeginTransaction();
        foreach (var (key, day, count) in pending)
        {
            var hours = HourlyBucket.Spread(count);
            for (int hour = 0; hour < 24; hour++)
            {
                if (hours[hour] == 0)
                    continue;

                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    $@"
                    INSERT INTO {store.HourlyTable} ({store.KeyColumn}, Day, Hour, Count)
                    VALUES (@k, @day, @hour, @count)
                    ON CONFLICT({store.KeyColumn}, Day, Hour) DO UPDATE SET Count = Count + excluded.Count";
                insert.Parameters.AddWithValue("@k", key);
                insert.Parameters.AddWithValue("@day", day);
                insert.Parameters.AddWithValue("@hour", hour);
                insert.Parameters.AddWithValue("@count", hours[hour]);
                insert.ExecuteNonQuery();
            }
        }

        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = $"DELETE FROM {store.DailyTable}";
            clear.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void TryVacuum(string path)
    {
        try
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "VACUUM";
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // VACUUM 失败（比如库被占用）不影响压缩结果，文件只是没缩小而已。
        }
    }
}

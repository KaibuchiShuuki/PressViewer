using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace PressViewer.Services;

/// <summary>趋势图的分桶粒度。</summary>
public enum TrendBucket
{
    Hour,
    Day,
}

/// <summary>一个可统计的输入源：键盘 / 鼠标 / 手柄。</summary>
public enum InputSource
{
    Keyboard,
    Mouse,
    Gamepad,
}

/// <summary>趋势图里的一个按键引用。</summary>
public sealed record KeyRef(InputSource Source, string Id, string Label)
{
    /// <summary>跨设备唯一键（键盘的 A 和手柄的 A 是两回事）。</summary>
    public string Token => $"{(int)Source}:{Id}";

    public override string ToString() => Label;

    public static KeyRef ForKeyboard(string id) => new(InputSource.Keyboard, id, id);

    public static KeyRef ForMouse(string id) =>
        new(
            InputSource.Mouse,
            id,
            id switch
            {
                "Left" => "左键",
                "Middle" => "中键",
                "Right" => "右键",
                _ => id,
            }
        );

    public static KeyRef ForGamepad(string id) =>
        new(InputSource.Gamepad, id, Models.GamepadButtonIds.Display(id));
}

/// <summary>
/// 按小时 / 按天读取任意按键的历史序列，供趋势页使用。
/// 数据来自三段：明细记录、按小时汇总、（早期的）按天汇总。
/// 按天汇总没有小时信息，用 <see cref="HourlyBucket.Spread"/> 摊平，保证总量不变。
/// </summary>
public static class InputHistoryService
{
    private sealed record Store(
        string FileName,
        string Table,
        string KeyColumn,
        string TimeColumn,
        string HourlyTable,
        string DailyTable
    );

    private static readonly Dictionary<InputSource, Store> Stores = new()
    {
        [InputSource.Keyboard] = new(
            "key_data.db",
            "KeyPressRecords",
            "Key",
            "PressTime",
            "KeyPressHourly",
            "KeyPressDaily"
        ),
        [InputSource.Mouse] = new(
            "click_data.db",
            "ClickRecords",
            "Button",
            "ClickTime",
            "ClickHourly",
            "ClickDaily"
        ),
        [InputSource.Gamepad] = new(
            "gamepad_data.db",
            "GamepadPressRecords",
            "Button",
            "PressTime",
            "GamepadPressHourly",
            "GamepadPressDaily"
        ),
    };

    /// <summary>
    /// 查询一组按键在 [from, to) 内的计数。
    /// 返回 token → (桶起点 → 次数)，桶起点按粒度对齐（小时桶对齐到整点，天桶对齐到零点）。
    /// </summary>
    public static Dictionary<string, Dictionary<DateTime, int>> Query(
        IEnumerable<KeyRef> keys,
        DateTime from,
        DateTime to,
        TrendBucket bucket
    )
    {
        var result = new Dictionary<string, Dictionary<DateTime, int>>(StringComparer.Ordinal);
        var bySource = keys.GroupBy(k => k.Source).ToList();
        if (bySource.Count == 0)
            return result;

        foreach (var group in bySource)
        {
            if (!Stores.TryGetValue(group.Key, out var store))
                continue;

            string path = Path.Combine(AppDataPathHelper.GetAppDataFolder(), store.FileName);
            if (!File.Exists(path))
                continue;

            var ids = group.Select(k => k.Id).Distinct(StringComparer.Ordinal).ToList();
            foreach (var item in group)
                result[item.Token] = new Dictionary<DateTime, int>();

            using var connection = new SqliteConnection($"Data Source={path}");
            try
            {
                connection.Open();
            }
            catch
            {
                continue;
            }

            MergeDetail(connection, store, group.Key, ids, from, to, bucket, result);
            MergeHourly(connection, store, group, from, to, bucket, result);
            MergeDaily(connection, store, group, from, to, bucket, result);
        }

        return result;
    }

    private static void MergeDetail(
        SqliteConnection connection,
        Store store,
        InputSource source,
        List<string> ids,
        DateTime from,
        DateTime to,
        TrendBucket bucket,
        Dictionary<string, Dictionary<DateTime, int>> result
    )
    {
        // 键盘库里存的是原始键名（Right / Left Windows …），界面选中的是键帽 id（→ / LWin …），
        // 所以查询时要把 id 展开成所有别名，否则方向键这类永远查不到。
        var queryIds = source == InputSource.Keyboard
            ? ids.SelectMany(Models.KeyboardKeyAlias.QueryNames).Distinct(StringComparer.Ordinal).ToList()
            : ids;

        using var cmd = connection.CreateCommand();
        var parameters = new List<string>();
        for (int i = 0; i < queryIds.Count; i++)
        {
            parameters.Add("@k" + i);
            cmd.Parameters.AddWithValue("@k" + i, queryIds[i]);
        }

        string slice = bucket == TrendBucket.Hour ? "13" : "10";
        cmd.CommandText =
            $@"
            SELECT {store.KeyColumn}, substr({store.TimeColumn}, 1, {slice}) AS Bucket, COUNT(*)
            FROM {store.Table}
            WHERE {store.TimeColumn} >= @from AND {store.TimeColumn} < @to
              AND {store.KeyColumn} IN ({string.Join(",", parameters)})
            GROUP BY {store.KeyColumn}, Bucket";
        cmd.Parameters.AddWithValue("@from", from.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@to", to.ToString("o", CultureInfo.InvariantCulture));

        string tokenOf(string id) => $"{(int)source}:{id}";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            if (source == InputSource.Keyboard)
                id = Models.KeyboardKeyAlias.ToId(id);
            string raw = reader.GetString(1);
            int count = reader.GetInt32(2);
            string token = tokenOf(id);
            if (!result.TryGetValue(token, out var series))
                continue;

            DateTime start = bucket == TrendBucket.Hour
                ? HourlyBucket.ToBucket(raw[..10], int.Parse(raw.Substring(11, 2), CultureInfo.InvariantCulture))
                : HourlyBucket.ToBucket(raw, 0);
            series[start] = series.GetValueOrDefault(start) + count;
        }
    }

    private static void MergeHourly(
        SqliteConnection connection,
        Store store,
        IGrouping<InputSource, KeyRef> group,
        DateTime from,
        DateTime to,
        TrendBucket bucket,
        Dictionary<string, Dictionary<DateTime, int>> result
    )
    {
        var ids = group.Select(k => k.Id).Distinct(StringComparer.Ordinal).ToList();
        var queryIds = group.Key == InputSource.Keyboard
            ? ids.SelectMany(Models.KeyboardKeyAlias.QueryNames).Distinct(StringComparer.Ordinal).ToList()
            : ids;
        using var cmd = connection.CreateCommand();
        var parameters = new List<string>();
        for (int i = 0; i < queryIds.Count; i++)
        {
            parameters.Add("@k" + i);
            cmd.Parameters.AddWithValue("@k" + i, queryIds[i]);
        }

        cmd.CommandText =
            $@"
            SELECT {store.KeyColumn}, Day, Hour, Count
            FROM {store.HourlyTable}
            WHERE Day >= @fromDay AND Day < @toDay
              AND {store.KeyColumn} IN ({string.Join(",", parameters)})";
        cmd.Parameters.AddWithValue("@fromDay", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@toDay", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        string tokenOf(string id) => $"{((int)group.Key)}:{id}";

        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string token = tokenOf(
                    group.Key == InputSource.Keyboard
                        ? Models.KeyboardKeyAlias.ToId(reader.GetString(0))
                        : reader.GetString(0)
                );
                string day = reader.GetString(1);
                int hour = reader.GetInt32(2);
                int count = reader.GetInt32(3);
                if (!result.TryGetValue(token, out var series))
                    continue;

                DateTime start =
                    bucket == TrendBucket.Hour
                        ? HourlyBucket.ToBucket(day, hour)
                        : HourlyBucket.ToBucket(day, 0);
                series[start] = series.GetValueOrDefault(start) + count;
            }
        }
        catch (SqliteException)
        {
            // 老库还没建小时表
        }
    }

    private static void MergeDaily(
        SqliteConnection connection,
        Store store,
        IGrouping<InputSource, KeyRef> group,
        DateTime from,
        DateTime to,
        TrendBucket bucket,
        Dictionary<string, Dictionary<DateTime, int>> result
    )
    {
        var ids = group.Select(k => k.Id).Distinct(StringComparer.Ordinal).ToList();
        var queryIds = group.Key == InputSource.Keyboard
            ? ids.SelectMany(Models.KeyboardKeyAlias.QueryNames).Distinct(StringComparer.Ordinal).ToList()
            : ids;
        using var cmd = connection.CreateCommand();
        var parameters = new List<string>();
        for (int i = 0; i < queryIds.Count; i++)
        {
            parameters.Add("@k" + i);
            cmd.Parameters.AddWithValue("@k" + i, queryIds[i]);
        }

        cmd.CommandText =
            $@"
            SELECT {store.KeyColumn}, Day, Count
            FROM {store.DailyTable}
            WHERE Day >= @fromDay AND Day < @toDay
              AND {store.KeyColumn} IN ({string.Join(",", parameters)})";
        cmd.Parameters.AddWithValue("@fromDay", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@toDay", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        string tokenOf(string id) => $"{((int)group.Key)}:{id}";

        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string token = tokenOf(
                    group.Key == InputSource.Keyboard
                        ? Models.KeyboardKeyAlias.ToId(reader.GetString(0))
                        : reader.GetString(0)
                );
                string day = reader.GetString(1);
                int count = reader.GetInt32(2);
                if (!result.TryGetValue(token, out var series))
                    continue;

                if (bucket == TrendBucket.Day)
                {
                    DateTime start = HourlyBucket.ToBucket(day, 0);
                    series[start] = series.GetValueOrDefault(start) + count;
                    continue;
                }

                var spread = HourlyBucket.Spread(count);
                for (int hour = 0; hour < 24; hour++)
                {
                    if (spread[hour] == 0)
                        continue;
                    DateTime start = HourlyBucket.ToBucket(day, hour);
                    series[start] = series.GetValueOrDefault(start) + spread[hour];
                }
            }
        }
        catch (SqliteException)
        {
            // 老库没有按天表
        }
    }
}

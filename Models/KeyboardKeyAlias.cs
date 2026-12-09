using System;
using System.Collections.Generic;
using System.Linq;

namespace PressViewer.Models;

/// <summary>
/// GetKeyNameText 的原始键名与界面键帽 id 的对应关系。
/// 采集入库时用原始名（Right / Left Windows …），界面上一律用键帽 id（→ / LWin …）；
/// 查询历史时要把 id 展开回所有可能的原始名，否则选了方向键也查不到记录。
/// </summary>
public static class KeyboardKeyAlias
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Left Windows"] = "LWin",
        ["Right Windows"] = "RWin",
        ["Windows"] = "LWin",
        ["Shift"] = "LShift",
        ["Right Shift"] = "RShift",
        ["Ctrl"] = "LCtrl",
        ["Right Ctrl"] = "RCtrl",
        ["Control"] = "LCtrl",
        ["Alt"] = "LAlt",
        ["Right Alt"] = "RAlt",
        ["Caps Lock"] = "Caps",
        ["Escape"] = "Esc",
        ["Print Screen"] = "PrtSc",
        ["Scroll Lock"] = "ScrLk",
        ["Insert"] = "Ins",
        ["Delete"] = "Del",
        ["Page Up"] = "PgUp",
        ["Page Down"] = "PgDn",
        ["Num Lock"] = "Num",
        ["Up"] = "↑",
        ["Down"] = "↓",
        ["Left"] = "←",
        ["Right"] = "→",
        ["上"] = "↑",
        ["下"] = "↓",
        ["左"] = "←",
        ["右"] = "→",
    };

    private static readonly Dictionary<string, string[]> Reverse = BuildReverse();

    public static string ToId(string rawName) =>
        Map.TryGetValue(rawName, out var id) ? id : rawName;

    /// <summary>查询时要用到的全部名字：键帽 id 本身，加上会被映射成它的原始名。</summary>
    public static IEnumerable<string> QueryNames(string id)
    {
        yield return id;
        if (!Reverse.TryGetValue(id, out var raws))
            yield break;
        foreach (var raw in raws)
            yield return raw;
    }

    private static Dictionary<string, string[]> BuildReverse()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in Map)
        {
            if (!map.TryGetValue(pair.Value, out var list))
                map[pair.Value] = list = new List<string>();
            list.Add(pair.Key);
        }
        return map.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
    }
}

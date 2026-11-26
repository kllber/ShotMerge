using System.Globalization;
using System.Text.RegularExpressions;

namespace ShotMerge.Core;

/// <summary>
/// 识别 Steam 外部副本文件名：AppID_时间戳_序号.扩展名。
/// 兼容不同来源的时间戳长度（Steam 官方通常是 14 位，但也存在 12/13 位等变体）。
/// </summary>
public static partial class ScreenshotName
{
    [GeneratedRegex(@"^(\d+)_(\d{10,16})_(\d+)\.[A-Za-z0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static bool TryParse(string fileName, out long appId) =>
        TryParse(fileName, out appId, out _);

    public static bool TryParse(string fileName, out long appId, out DateTime timestamp)
    {
        appId = 0;
        timestamp = default;

        var m = Pattern().Match(fileName);
        if (!m.Success) return false;
        if (!long.TryParse(m.Groups[1].Value, out appId)) return false;

        if (!TryParseTimestamp(m.Groups[2].Value, out timestamp))
            timestamp = default;

        // AppID 有效即视为截图；时间戳无法解析时只影响排序，不影响归类。
        return true;
    }

    /// <summary>
    /// 宽松解析时间戳。
    /// 主要兼容两种：yyyyMMddHHmmss（14 位）和 yyyyMMddHmmss（13 位，小时不补零）。
    /// </summary>
    private static bool TryParseTimestamp(string raw, out DateTime timestamp)
    {
        timestamp = default;
        if (raw.Length < 10 || raw.Length > 16) return false;
        if (!int.TryParse(raw[..4], out var year)) return false;

        // 优先按 2 位月/日解析；失败再尝试 1 位变体。
        var dateSplits = new (int MonthLen, int DayLen)[]
        {
            (2, 2), (2, 1), (1, 2), (1, 1),
        };

        foreach (var (monthLen, dayLen) in dateSplits)
        {
            var dateLen = 4 + monthLen + dayLen;
            var restLen = raw.Length - dateLen;
            if (restLen < 3 || restLen > 6) continue;

            if (!int.TryParse(raw.AsSpan(4, monthLen), out var month)) continue;
            if (!int.TryParse(raw.AsSpan(4 + monthLen, dayLen), out var day)) continue;
            if (month is < 1 or > 12 || day is < 1 or > 31) continue;

            var rest = raw[dateLen..];

            // 观察到的格式：13 位 = 小时 1 位 + 分秒 2 位；14 位 = 时分秒各 2 位。
            var timeSplits = restLen switch
            {
                6 => new[] { (2, 2, 2) },
                5 => new[] { (1, 2, 2) },
                4 => new[] { (2, 1, 1), (1, 1, 2), (1, 2, 1) },
                3 => new[] { (1, 1, 1) },
                _ => Array.Empty<(int, int, int)>(),
            };

            foreach (var (hourLen, minuteLen, secondLen) in timeSplits)
            {
                if (!int.TryParse(rest.AsSpan(0, hourLen), out var hour)) continue;
                if (!int.TryParse(rest.AsSpan(hourLen, minuteLen), out var minute)) continue;
                if (!int.TryParse(rest.AsSpan(hourLen + minuteLen, secondLen), out var second)) continue;
                if (hour > 23 || minute > 59 || second > 59) continue;

                try
                {
                    timestamp = new DateTime(year, month, day, hour, minute, second);
                    return true;
                }
                catch
                {
                    // 无效日期，继续尝试其他拆分
                }
            }
        }

        return false;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace ShotMerge.Core;

/// <summary>截图归档命名规则：游戏名_AppID，ID 为最后一个下划线后的纯数字。</summary>
public static partial class Naming
{
    public const string UnknownGamePrefix = "未查询到游戏名";

    // Steam 客户端的特殊 AppID：系统界面/截图相关，不是普通游戏。
    public const long SteamShellAppId = 7;
    public const string SteamShellGameName = "steam系统界面截图";

    // 固定按 Windows 规则清理，保证在 Linux 上开发、Windows 上使用时命名一致。
    private static readonly char[] WindowsInvalidChars =
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
    };

    [GeneratedRegex(@"_(\d+)$")]
    private static partial Regex AppIdSuffix();

    public static string? SpecialGameName(long appId) =>
        appId == SteamShellAppId ? SteamShellGameName : null;

    public static string BuildFolderName(string? gameName, long appId)
    {
        var name = SpecialGameName(appId)
                   ?? (string.IsNullOrWhiteSpace(gameName) ? UnknownGamePrefix : SanitizeName(gameName!));
        if (name.Length == 0) name = UnknownGamePrefix;
        return $"{name}_{appId}";
    }

    /// <summary>只认末尾的 _数字 作为 AppID，名字部分可任意修改。</summary>
    public static bool TryParseAppId(string folderName, out long appId)
    {
        appId = 0;
        var m = AppIdSuffix().Match(folderName);
        return m.Success && long.TryParse(m.Groups[1].Value, out appId);
    }

    public static string SanitizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            var invalid = char.IsControl(c) || Array.IndexOf(WindowsInvalidChars, c) >= 0;
            sb.Append(invalid ? '_' : c);
        }

        var result = sb.ToString().Trim().TrimEnd('.', ' ');

        // Windows 路径长度兜底：名字部分最多 80 字符（AppID 仍保留）
        if (result.Length > 80)
            result = result[..80].TrimEnd('.', ' ');

        // Windows 保留名兜底
        var reserved = new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };
        if (reserved.Contains(result, StringComparer.OrdinalIgnoreCase))
            result = "_" + result;

        return result;
    }
}

using Microsoft.Win32;

namespace ShotMerge.Server;

/// <summary>
/// 兼容旧接口：只读取 Steam 注册表状态。
/// 现在的自动整理优先使用 SteamGameLibrary 的进程路径检测；
/// 注册表只在进程检测不可用时兜底。
/// 非 Windows 或读取失败时返回 null。
/// </summary>
public static class SteamGameState
{
    public static bool? IsRunning(long appId)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Valve\Steam\Apps\{appId}");

            var value = key?.GetValue("Running");
            if (value is null) return null;

            return Convert.ToInt32(value) != 0;
        }
        catch
        {
            return null;
        }
    }
}

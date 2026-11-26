using ShotMerge.Server;

namespace ShotMerge.Secondary;

/// <summary>
/// 复用主端的 Steam 只读检测：
///   1. SteamGameLibrary：libraryfolders.vdf + 所有 appmanifest 元数据 + 进程路径
///   2. SteamGameState：注册表 Running 兜底
///
/// 只在有截图待判定时调用；内部已有 appmanifest 5 分钟缓存、进程 3 秒缓存，
/// 空闲时不做进程枚举。
/// </summary>
public static class GameProbe
{
    public static bool? IsAppRunning(long appId)
    {
        var local = SteamGameLibrary.IsAppRunning(appId);
        if (local.HasValue) return local;
        return SteamGameState.IsRunning(appId);
    }

    public static string? TryGetGameName(long appId) =>
        SteamGameLibrary.TryGetGameName(appId);

    /// <summary>侧边栏/概览显示用；只在窗口可见时低频调用。</summary>
    public static IReadOnlyList<SteamInstalledGame> GetRunningGames() =>
        SteamGameLibrary.GetRunningGames();
}

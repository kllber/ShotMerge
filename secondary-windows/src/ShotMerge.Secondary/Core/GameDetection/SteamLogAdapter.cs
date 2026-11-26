namespace ShotMerge.Server;

/// <summary>
/// 共享的 SteamGameLibrary 只依赖 AppLog；这里把它接到次端独立日志，
/// 不引入主端 Server/App 程序集。
/// </summary>
internal static class AppLog
{
    public static void Info(string message) => ShotMerge.Secondary.SecondaryLog.Info(message);
    public static void Warn(string message) => ShotMerge.Secondary.SecondaryLog.Warn(message);

    public static void Error(string message, Exception? ex = null) =>
        ShotMerge.Secondary.SecondaryLog.Error(message, ex);
}

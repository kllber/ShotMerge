namespace ShotMerge.Secondary;

/// <summary>次端独立日志，2 MB 轮转；不写主端日志，也不写系统目录。</summary>
public static class SecondaryLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : message + Environment.NewLine + ex);

    private static void Write(string level, string message)
    {
        try
        {
            SecondaryPaths.Ensure();
            lock (Gate)
            {
                try
                {
                    if (File.Exists(SecondaryPaths.LogPath) &&
                        new FileInfo(SecondaryPaths.LogPath).Length > MaxBytes)
                    {
                        var old = SecondaryPaths.LogPath + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(SecondaryPaths.LogPath, old);
                    }
                }
                catch
                {
                    // 轮转失败不影响主流程。
                }

                File.AppendAllText(
                    SecondaryPaths.LogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败不影响上传。
        }
    }
}

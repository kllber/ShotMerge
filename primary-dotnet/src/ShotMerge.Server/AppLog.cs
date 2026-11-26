namespace ShotMerge.Server;

/// <summary>极简文件日志（绿色版：写在软件目录 logs/ 下，不写系统盘）。</summary>
public static class AppLog
{
    private static readonly object Lock = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    public static string LogPath => Path.Combine(AppConfig.DataRoot, "logs", "app.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : message + Environment.NewLine + ex);

    private static void Write(string level, string message)
    {
        try
        {
            var path = LogPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            lock (Lock)
            {
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    {
                        var old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                }
                catch { /* 轮转失败不阻断 */ }

                File.AppendAllText(
                    path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}");
            }
        }
        catch { /* 日志失败不影响运行 */ }
    }
}

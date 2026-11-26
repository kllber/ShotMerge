using System;
using System.IO;
using System.Threading;
using ShotMerge.Server;

namespace ShotMerge.App;

/// <summary>单实例锁。重启时需要允许新进程短暂等待旧进程释放锁。</summary>
public static class SingleInstance
{
    private static FileStream? _lock;

    public static bool TryAcquire(int waitMillis, out string? error)
    {
        error = null;
        var path = Path.Combine(AppConfig.DataRoot, "data", "app.lock");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var deadline = Environment.TickCount64 + Math.Max(0, waitMillis);

        while (true)
        {
            try
            {
                _lock = new FileStream(
                    path, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    error = "另一个 ShotMerge 实例正在运行。";
                    return false;
                }
                Thread.Sleep(120);
            }
            catch (Exception ex)
            {
                error = "无法创建单实例锁：" + ex.Message;
                return false;
            }
        }
    }

    public static void Release()
    {
        try { _lock?.Dispose(); } catch { }
        _lock = null;
    }
}

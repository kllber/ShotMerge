namespace ShotMerge.Secondary;

/// <summary>次端单实例锁；与主端的 app.lock 分开。</summary>
public static class SingleInstance
{
    private static FileStream? _lock;

    public static bool TryAcquire(out string? error)
    {
        error = null;
        try
        {
            SecondaryPaths.Ensure();
            _lock = new FileStream(
                SecondaryPaths.LockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void Release()
    {
        try { _lock?.Dispose(); } catch { }
        _lock = null;
    }
}

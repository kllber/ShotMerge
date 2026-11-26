using System;
using System.Threading;
using System.Threading.Tasks;

namespace ShotMerge.Server;

/// <summary>
/// 接收服务/自动整理器的生命周期。截图目录改变时可以软重启服务，
/// 不需要退出整个 Avalonia 进程，也不会让 UI 丢状态。
/// </summary>
public static class ServerRuntime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static CancellationTokenSource? _cts;
    private static Task? _task;

    public static void Start()
    {
        lock (Gate)
        {
            if (_task is not null) return;
            StartCore();
        }
    }

    public static async Task RestartAsync()
    {
        await Gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            StartCore();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>程序退出时调用；不等待，避免卡关闭流程。</summary>
    public static void Stop()
    {
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>程序退出/应用重启前调用，等待端口和 watcher 释放。</summary>
    public static async Task StopAsync()
    {
        await Gate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void StartCore()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _task = Task.Run(async () =>
        {
            try
            {
                await ServerHost.RunAsync(ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Error("server error", ex);
            }
        }, ct);
    }

    private static async Task StopCoreAsync()
    {
        var cts = _cts;
        var task = _task;
        _cts = null;
        _task = null;

        if (cts is null) return;

        AppLog.Info("接收服务停止中…");
        try { cts.Cancel(); } catch { }

        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                AppLog.Warn("接收服务停止超时，继续启动新实例");
            }
            catch (Exception ex)
            {
                AppLog.Warn("接收服务停止异常：" + ex.Message);
            }
        }

        try { cts.Dispose(); } catch { }
        AppLog.Info("接收服务停止完成");
    }
}
